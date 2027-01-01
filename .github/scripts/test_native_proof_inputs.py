"""Offline contracts for the CI cache, artifact and completion boundaries."""
import importlib.util
import io
import json
import os
from pathlib import Path
import tarfile
import tempfile
import unittest
from unittest.mock import patch


SPEC = importlib.util.spec_from_file_location('native_inputs', Path(__file__).with_name('native_proof_inputs.py'))
native = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(native)


CLEAN_AUDIT = 'Build succeeded.\n    0 Warning(s)\n    0 Error(s)\nTime Elapsed 00:00:01.23\n'


class NativeProofInputsTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name) / 'producer'
        self.root.mkdir()
        self.addCleanup(patch.stopall)
        patch.object(native, 'ROOT', self.root).start()
        self.spec = dict(family='legacy', sourceCommit='a' * 40, originalCommit='c' * 40, directory='baseline', environment='BASELINE')
        patch.object(native, 'specs', return_value=[self.spec]).start()
        patch.object(native, 'git', side_effect=lambda *args, **kwargs: '' if args[0] == 'status' else (self.spec['sourceCommit'] if kwargs.get('cwd') == self.frozen else 'b' * 40)).start()
        patch.dict(os.environ, GITHUB_SHA='b' * 40, GITHUB_RUN_ID='123', GITHUB_RUN_ATTEMPT='2',
                   GITHUB_OUTPUT=str(self.root / 'output'), RUNNER_TEMP=self.temporary.name).start()
        self.write('global.json', json.dumps({'sdk': {'version': '10.0.403'}}))
        self.frozen = Path(self.temporary.name) / 'frozen'
        self.frozen.mkdir()
        (self.frozen / 'global.json').write_text(json.dumps({'sdk': {'version': '10.0.405'}}))
        (self.frozen / 'packages.lock.json').write_text('frozen lock')
        patch.object(native, 'checkout', return_value=self.frozen).start()
        patch.object(native, 'audit_preflight', side_effect=lambda spec, source, rid: self.audit(spec, source, rid)).start()

    def write(self, relative, content):
        path = self.root / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content)
        return path

    def audit(self, spec, source, rid='linux-x64'):
        directory = native.audit_directory(spec)
        directory.mkdir(parents=True, exist_ok=True)
        streams = {'stdout': CLEAN_AUDIT.encode(), 'stderr': b''}
        for name, payload in streams.items():
            (directory / name).write_bytes(payload)
        native.write_json(directory / 'command.json', dict(
            argv=native.audit_command(), cwd=str(source), pid=1, deadlineSeconds=600))
        native.write_json(directory / 'exit.json', dict(
            exitCode=0, stdoutBytes=len(streams['stdout']), stderrBytes=0))
        identity = native.producer_inputs(spec, source)
        value = native.audit_receipt(spec, identity, rid)
        native.write_json(directory / 'audit.json', value)
        return value

    def receipt(self):
        binary = self.write('.ci-native/baselines/legacy/skillview', 'frozen tool')
        binary.chmod(0o755)
        value = dict(schema=4, sourceCommit=self.spec['sourceCommit'], trackedClean=True, binarySha256=native.digest(binary),
                     cacheKey='cache-key', rid='linux-x64', currentSdk='10.0.403', sdk='10.0.405',
                     sourceInputs=native.producer_inputs(self.spec, self.frozen), recipe=list(native.PUBLISH))
        native.write_json(binary.parent / 'source-receipt.json', value)
        self.audit(self.spec, self.frozen)
        return binary, value

    def plan_value(self):
        return dict(schema=4, cacheKey='cache-key', inputs=dict(rid='linux-x64', sdk='10.0.403',
            dependencies={'current': native.source_inputs(self.root)['dependencies']},
            producers={'legacy': native.producer_inputs(self.spec, self.frozen)}), sources=[self.spec])

    def archive(self):
        self.receipt()
        self.write('.ci-native/baseline-plan.json', json.dumps(self.plan_value()))
        for relative in ('dist/app/skillview', 'dist/ext/gh-skillview',
                         'tests/SkillView.MaintenanceProof/bin/Release/net11.0/SkillView.MaintenanceProof.dll'):
            self.write(relative, relative).chmod(0o755)
        for version, name in [('2.102.0', 'minimum'), ('2.108.0', 'current')]:
            binary = self.write('.ci-native/gh-' + name + '/gh', version)
            binary.chmod(0o755)
            native.write_json(binary.parent / 'source.json', dict(version=version, rid='linux-x64',
                                                                 binarySha256=native.digest(binary)))
        native.pack('linux-x64')
        return (self.root / '.ci-native/native-proof-inputs.tar').read_bytes()

    def extract(self, data):
        destination = Path(self.temporary.name) / 'consumer'
        destination.mkdir(exist_ok=True)
        (destination / '.ci-native').mkdir(exist_ok=True)
        (destination / '.ci-native/native-proof-inputs.tar').write_bytes(data)
        (destination / 'global.json').write_text((self.root / 'global.json').read_text())
        with patch.object(native, 'ROOT', destination):
            native.unpack('linux-x64')
        return destination

    @staticmethod
    def rewrite(data, change):
        output = io.BytesIO()
        with tarfile.open(fileobj=io.BytesIO(data)) as source, tarfile.open(fileobj=output, mode='w') as target:
            for member in source.getmembers():
                content = source.extractfile(member).read()
                member, content = change(member, content)
                member.size = len(content)
                target.addfile(member, io.BytesIO(content))
        return output.getvalue()

    def test_cache_receipt_requires_exact_source_recipe_sdk_and_bytes(self):
        binary, receipt = self.receipt()
        self.assertEqual(native.verify_producer(binary.parent, self.spec, 'cache-key', 'linux-x64', native.producer_inputs(self.spec, self.frozen)), binary)
        for field, bad in [('sourceCommit', 'c' * 40), ('trackedClean', False), ('cacheKey', 'old-key'),
                           ('rid', 'osx-arm64'), ('sdk', '10.0.101'), ('currentSdk', '10.0.405'),
                           ('schema', 1), ('schema', 2), ('sourceInputs', {}), ('recipe', []), ('binarySha256', '0' * 64)]:
            with self.subTest(field=field):
                value = {**receipt, field: bad}
                native.write_json(binary.parent / 'source-receipt.json', value)
                with self.assertRaises(ValueError):
                    native.verify_producer(binary.parent, self.spec, 'cache-key', 'linux-x64', native.producer_inputs(self.spec, self.frozen))
        native.write_json(binary.parent / 'source-receipt.json', receipt)
        binary.write_text('corrupt cache bytes')
        with self.assertRaises(ValueError):
            native.verify_producer(binary.parent, self.spec, 'cache-key', 'linux-x64', native.producer_inputs(self.spec, self.frozen))

    def test_plan_key_changes_with_lock_and_runner_image(self):
        source = self.frozen
        lock = source / 'packages.lock.json'
        lock.write_text('first lock')
        with patch.object(native, 'checkout', return_value=source), patch.object(
                native.subprocess, 'check_output', side_effect=lambda *args, **kwargs:
                    native.selected_sdk(kwargs['cwd']) + '\n'):
            native.plan('linux-x64')
            first = json.loads((self.root / '.ci-native/baseline-plan.json').read_text())['cacheKey']
            lock.write_text('new lock')
            native.plan('linux-x64')
            second = json.loads((self.root / '.ci-native/baseline-plan.json').read_text())['cacheKey']
            self.assertNotEqual(first, second)
            with patch.dict(os.environ, ImageVersion='new-image'):
                native.plan('linux-x64')
            self.assertNotEqual(second, json.loads((self.root / '.ci-native/baseline-plan.json').read_text())['cacheKey'])
        with patch.object(native.subprocess, 'check_output', return_value='10.0.402\n'):
            with self.assertRaises(ValueError):
                native.plan('linux-x64')

    def test_cached_prepare_rechecks_source_receipt_and_runs_version_without_publish(self):
        self.receipt()
        self.write('.ci-native/baseline-plan.json', json.dumps(self.plan_value()))
        with patch.object(native.subprocess, 'check_output', side_effect=lambda *args, **kwargs:
                          native.selected_sdk(kwargs['cwd']) + '\n') as selected, patch.object(native.subprocess, 'run') as run:
            native.prepare('linux-x64')
            self.assertEqual([call.kwargs['cwd'] for call in selected.call_args_list], [self.root, self.frozen])
            self.assertEqual(run.call_count, 1)
            self.assertEqual(run.call_args.args[0][-1], '--version')
        with patch.object(native.subprocess, 'check_output', return_value='10.0.403\n'), patch.object(
                native, 'checkout', side_effect=ValueError('dirty frozen source')):
            with self.assertRaisesRegex(ValueError, 'dirty frozen source'):
                native.prepare('linux-x64')

    def test_artifact_round_trip_binds_file_bytes_and_preserves_executable_modes(self):
        destination = self.extract(self.archive())
        self.assertEqual((destination / 'dist/app/skillview').read_text(), 'dist/app/skillview')
        if os.name != 'nt':
            for relative in ('dist/app/skillview', '.ci-native/baselines/legacy/skillview', '.ci-native/gh-current/gh'):
                self.assertEqual((destination / relative).stat().st_mode & 0o777, 0o755)

    def test_artifact_rejects_wrong_commit_rid_file_set_or_checksum(self):
        original = self.archive()
        cases = [('commit', 'c' * 40), ('rid', 'osx-arm64'), ('files', {})]
        for field, value in cases:
            with self.subTest(field=field):
                def mutate(member, content):
                    if member.name.endswith('native-inputs-manifest.json'):
                        manifest = json.loads(content)
                        manifest[field] = value
                        content = json.dumps(manifest).encode()
                    return member, content
                with self.assertRaises(ValueError):
                    self.extract(self.rewrite(original, mutate))
        corrupted = self.rewrite(original, lambda member, content: (
            member, b'corrupted' if member.name == 'dist/app/skillview' else content))
        with self.assertRaises(ValueError):
            self.extract(corrupted)

    def test_artifact_rejects_traversal_links_and_unsafe_names_before_writes(self):
        original = self.archive()
        for name in ('../outside', '/absolute', 'dist/app/../outside', 'dist\\app\\tool',
                     'dist/app/C:tool', 'src/tool', '.ci-native//tool'):
            with self.subTest(name=name):
                self.assertFalse(native.safe_member(name))
                def mutate(member, content):
                    member.name = name
                    return member, content
                with self.assertRaises(ValueError):
                    self.extract(self.rewrite(original, mutate))
        for kind in (tarfile.SYMTYPE, tarfile.LNKTYPE, tarfile.DIRTYPE):
            def mutate(member, content):
                member.type = kind
                member.linkname = 'outside'
                return member, content
            with self.assertRaises(ValueError):
                self.extract(self.rewrite(original, mutate))

    def test_stage_selects_exact_historical_families_and_preserves_verified_bytes(self):
        binary, receipt = self.receipt()
        families = [dict(family=family, sourceCommit=self.spec['sourceCommit'], originalCommit=self.spec['originalCommit'],
                         directory=directory, environment=environment)
                    for family, _, _, directory, environment in native.FAMILIES]
        for spec in families:
            self.write('.ci-native/baselines/' + spec['family'] + '/skillview', binary.read_text())
            native.write_json(self.root / '.ci-native/baselines' / spec['family'] / 'source-receipt.json', receipt)
        self.write('.ci-native/native-inputs-manifest.json', json.dumps(dict(schema=4, currentSdk='10.0.403',
            cacheKey='cache-key', producerInputs={spec['family']: native.producer_inputs(spec, self.frozen) for spec in families})))
        for spec in families:
            source = self.root / ('checkout-' + spec['family'])
            source.mkdir()
            for name in ('global.json', 'packages.lock.json'):
                (source / name).write_bytes((self.frozen / name).read_bytes())
        environment = self.root / 'environment'
        path_file = self.root / 'path'
        def checkout(spec):
            return self.root / ('checkout-' + spec['family'])
        for spec in families:
            self.audit(spec, checkout(spec))
        for shard, expected in [('owners', families[1:2]), ('sources', families), ('inspection-unpin', families[:2])]:
            with self.subTest(shard=shard), patch.object(native, 'specs', return_value=families), patch.object(
                    native, 'checkout', side_effect=checkout), patch.dict(
                    os.environ, GITHUB_ENV=str(environment), GITHUB_PATH=str(path_file)):
                environment.write_text('')
                path_file.write_text('')
                native.stage('linux-x64', shard)
                self.assertEqual(environment.read_text().splitlines(),
                                 [spec['environment'] + '=' + str(checkout(spec)) for spec in expected])
                self.assertEqual(path_file.read_text(), str(self.root / '.ci-native/gh-current') + '\n')
                for spec in expected:
                    self.assertEqual((checkout(spec) / 'dist/app/skillview').read_bytes(), binary.read_bytes())

    def test_uncached_prepare_uses_frozen_cwd_and_binds_both_sdks_without_rewriting_inputs(self):
        self.write('.ci-native/baseline-plan.json', json.dumps(self.plan_value()))
        before = native.producer_inputs(self.spec, self.frozen)
        def run(argv, **kwargs):
            if argv[0] == 'dotnet':
                self.assertEqual(kwargs['cwd'], self.frozen)
                self.assertEqual(argv[1], 'publish')
                self.assertEqual(argv[3:3 + len(native.PUBLISH)], list(native.PUBLISH))
                output = self.frozen / 'dist/app/skillview'
                output.parent.mkdir(parents=True)
                output.write_text('exact frozen binary')
                output.chmod(0o755)
        with patch.object(native.subprocess, 'check_output', side_effect=lambda *args, **kwargs:
                          native.selected_sdk(kwargs['cwd']) + '\n'), patch.object(native.subprocess, 'run', side_effect=run):
            native.prepare('linux-x64')
        receipt = json.loads((self.root / '.ci-native/baselines/legacy/source-receipt.json').read_text())
        self.assertEqual(receipt['schema'], 4)
        self.assertEqual(receipt['sdk'], '10.0.405')
        self.assertEqual(receipt['currentSdk'], '10.0.403')
        self.assertEqual(receipt['sourceInputs'], before)
        self.assertEqual(native.producer_inputs(self.spec, self.frozen), before)

    def test_wrong_actual_frozen_sdk_or_changed_input_refuses_before_publish(self):
        self.write('.ci-native/baseline-plan.json', json.dumps(self.plan_value()))
        with patch.object(native.subprocess, 'check_output', return_value='10.0.403\n'), patch.object(native.subprocess, 'run') as run:
            with self.assertRaises(ValueError):
                native.prepare('linux-x64')
            run.assert_not_called()
        (self.frozen / 'packages.lock.json').write_text('changed lock')
        with patch.object(native.subprocess, 'check_output', return_value='10.0.403\n'), patch.object(native.subprocess, 'run') as run:
            with self.assertRaises(ValueError):
                native.prepare('linux-x64')
            run.assert_not_called()

    def test_frozen_sdk_export_is_validated_and_changes_cache_identity(self):
        with patch.object(native.subprocess, 'check_output', side_effect=lambda *args, **kwargs:
                    native.selected_sdk(kwargs['cwd']) + '\n'):
            native.plan('linux-x64')
            first = json.loads((self.root / '.ci-native/baseline-plan.json').read_text())
            self.assertEqual(first['schema'], 4)
            self.assertTrue(first['cacheKey'].startswith('native-producers-v4-'))
            self.assertEqual(first['inputs']['sdk'], '10.0.403')
            self.assertEqual(first['inputs']['producers']['legacy']['sdk'], '10.0.405')
            self.assertIn('frozen-sdks<<FROZEN_SDK_LIST\n10.0.405\nFROZEN_SDK_LIST', (self.root / 'output').read_text())
            (self.frozen / 'global.json').write_text(json.dumps({'sdk': {'version': '10.0.402'}}))
            with self.assertRaisesRegex(ValueError, 'Unexpected historical SDK'):
                native.plan('linux-x64')
            (self.frozen / 'global.json').write_text(json.dumps({'sdk': {'version': '10.0.402\nmalicious'}}))
            with self.assertRaises(ValueError):
                native.plan('linux-x64')

    def test_transfer_rejects_old_schema_or_forged_frozen_sdk_and_lock_bindings(self):
        original = self.archive()
        for field, bad in [('schema', 1), ('currentSdk', '10.0.405'), ('producerInputs', {})]:
            with self.subTest(field=field):
                def mutate(member, content):
                    if member.name.endswith('native-inputs-manifest.json'):
                        manifest = json.loads(content)
                        manifest[field] = bad
                        content = json.dumps(manifest).encode()
                    return member, content
                with self.assertRaises(ValueError):
                    self.extract(self.rewrite(original, mutate))
        (self.frozen / 'packages.lock.json').write_text('new historical lock is forbidden')
        with self.assertRaises(ValueError):
            self.extract(original)

    def test_cache_rejects_missing_fresh_audit_or_mixed_original_source(self):
        binary, _ = self.receipt()
        identity = native.producer_inputs(self.spec, self.frozen)
        directory = native.audit_directory(self.spec)
        audit = directory / 'audit.json'
        audit.unlink()
        with self.assertRaises(FileNotFoundError):
            native.verify_producer(binary.parent, self.spec, 'cache-key', 'linux-x64', identity)
        valid = self.audit(self.spec, self.frozen)
        native.write_json(audit, {**valid, 'sourceInputs': {**identity, 'originalCommit': 'f' * 40}})
        with self.assertRaisesRegex(ValueError, 'stale or mixed-source'):
            native.verify_producer(binary.parent, self.spec, 'cache-key', 'linux-x64', identity)
        native.write_json(audit, valid)
        command = directory / 'command.json'
        argv = json.loads(command.read_text())
        native.write_json(command, {**argv, 'cwd': str(self.root)})
        with self.assertRaisesRegex(ValueError, 'stale or mixed-source'):
            native.verify_producer(binary.parent, self.spec, 'cache-key', 'linux-x64', identity)
        argv['argv'].append('-p:NuGetAudit=false')
        native.write_json(command, argv)
        with self.assertRaisesRegex(ValueError, 'unexpected restore command'):
            native.verify_producer(binary.parent, self.spec, 'cache-key', 'linux-x64', identity)

    def test_successful_audit_requires_complete_output_without_nuget_diagnostics(self):
        streams = {'stdout': CLEAN_AUDIT.encode(), 'stderr': b''}
        exit_record = dict(exitCode=0, stdoutBytes=len(streams['stdout']), stderrBytes=0)
        native.clean_audit(streams, exit_record)
        for stdout, stderr, code in [
            (b'', b'', 0),
            (streams['stdout'].replace(b'0 Warning', b'1 Warning'), b'', 0),
            (streams['stdout'], b'warning NU1903: unexpected package advisory', 0),
            (streams['stdout'], b'error NU1900: unavailable audit feed', 0),
            (streams['stdout'], b'', 1),
        ]:
            with self.subTest(stdout=stdout, stderr=stderr, code=code), self.assertRaises(ValueError):
                native.clean_audit(dict(stdout=stdout, stderr=stderr),
                                   dict(exitCode=code, stdoutBytes=len(stdout), stderrBytes=len(stderr)))

    def test_completion_requires_all_shards_from_same_run_commit_and_current_or_earlier_attempt(self):
        for shard in native.SHARDS:
            native.completion('linux-x64', shard)
        native.verify_completions('linux-x64')
        path = self.root / 'dist/proof-completion/linux-x64-owners.json'
        valid = json.loads(path.read_text())
        native.write_json(path, {**valid, 'attempt': '1'})
        native.verify_completions('linux-x64')  # A successful shard retained by rerun-failed-jobs.
        for field, bad in [('run', 'other'), ('attempt', '3'), ('attempt', '0'), ('attempt', True),
                           ('attempt', 'unknown'), ('commit', 'c' * 40), ('rid', 'win-x64')]:
            with self.subTest(field=field):
                native.write_json(path, {**valid, field: bad})
                with self.assertRaises(ValueError):
                    native.verify_completions('linux-x64')
        path.unlink()
        with self.assertRaises(ValueError):
            native.verify_completions('linux-x64')


    def test_servicing_checks_parent_and_limits_changes_to_build_dependencies(self):
        self.frozen.joinpath('src/SkillView.Core').mkdir(parents=True)
        self.frozen.joinpath('src/SkillView.Core/SkillView.Core.csproj').write_text(
            '<PackageReference Include="YamlDotNet" Version="18.1.2" />')
        parent = self.spec['originalCommit']
        child = self.spec['sourceCommit']
        project = 'src/SkillView.Core/SkillView.Core.csproj'
        old_project = '<PackageReference Include="YamlDotNet" Version="18.1.0" />'
        old_config = json.dumps({'sdk': {'version': '10.0.402'}})
        def verify(changed=(), parents=f'{child} {parent}'):
            with patch.object(native, 'git', side_effect=[
                    parents, '\n'.join(['global.json', project, *changed]), old_config, old_project]):
                native.verify_serviced_source(self.spec, self.frozen)
        verify(['src/SkillView.Core/packages.lock.json'])
        with self.assertRaisesRegex(ValueError, 'exactly its original commit'):
            verify(parents=f'{child} {parent} extra')
        with self.assertRaisesRegex(ValueError, 'outside its build dependencies'):
            verify(['src/SkillView.Core/Unexpected.cs'])
        self.frozen.joinpath(project).write_text(old_project)
        with self.assertRaisesRegex(ValueError, 'YAML servicing patch'):
            verify()

    def test_historical_publish_rejects_diagnostics_and_nonhistorical_source(self):
        self.receipt()
        def publish(argv, **kwargs):
            self.assertIn('-p:NuGetAudit=true', argv)
            self.assertIn('-warnaserror:IL2026', argv)
            kwargs['stderr'].write(b'warning NU1903: unexpected vulnerability')
        with patch.object(native.subprocess, 'run', side_effect=publish):
            with self.assertRaisesRegex(ValueError, 'unexpected NuGet diagnostic'):
                native.publish_frozen(self.frozen, self.spec, 'linux-x64')
        with patch.object(native.subprocess, 'run') as run:
            with self.assertRaises(ValueError):
                native.publish_frozen(self.root, self.spec, 'linux-x64')
            run.assert_not_called()

    def test_always_receipts_select_only_exact_named_audit_leaves_including_failures(self):
        workflow = Path(native.__file__).parents[1] / 'workflows/ci.yml'
        text = workflow.read_text()
        block = text.split('      - name: Retain frozen source and recipe receipts\n', 1)[1].split('\n  aot-proof:', 1)[0]
        self.assertIn('        if: always()\n', block)
        self.assertIn('          include-hidden-files: true\n', block)
        self.assertIn('          retention-days: 14\n', block)
        self.assertIn('          if-no-files-found: warn\n', block)
        path_block = block.split('          path: |\n', 1)[1].split('          include-hidden-files:', 1)[0]
        paths = {line.strip() for line in path_block.splitlines() if line.strip()}
        expected = {'.ci-native/baseline-plan.json', '.ci-native/baselines/*/source-receipt.json',
                    '.ci-native/native-inputs-manifest.json'}
        expected |= {'.ci-native/frozen-audits/*/' + leaf for leaf in [
            'stdout', 'stderr', 'publish.stdout', 'publish.stderr', 'command.json', 'exit.json', 'audit.json', 'STOP.json']}
        self.assertEqual(paths, expected)
        self.assertTrue(all('**' not in path for path in paths))



if __name__ == '__main__':
    unittest.main()
