# CI scope and native proof inputs

`ci.yml` skips managed/native verification only after the scope job successfully
classifies every changed path as user/agent documentation, screenshots/animations or a
known static-site file. The allowlist lives in
`.github/scripts/ci-change-scope.js`. Root `AGENTS.md` and regular `.md` files
under `docs/` and `agent_docs/` qualify. Executable modes, links, nested
`AGENTS.md`/`SKILL.md`, hidden paths, proof inputs, workflows, dependencies,
source, tests and unknown paths require full verification. Active native proof
code lives in `tests/native/`; every change there retains full verification. Exact base/head commits
and NUL-delimited raw Git records preserve unusual filenames, both rename paths
and file modes. Missing commits, failed/bounded/malformed captures and empty
diffs require full verification. Workflow lint, its helper tests and site checks
retain their existing coverage.

Scope classification uses only the event checkout and its two-level history;
it never fetches event-supplied revisions separately. A PR merge checkout includes
both comparison parents. Pushes with older unavailable base commits simply run
full verification.

Each RID's `aot-build` job publishes the current standalone app and extension
sequentially, builds the complete maintenance proof host, and prepares both
checksum-verified gh versions. Only frozen historical producer binaries and
their source/recipe receipts enter the reusable cache. Cache identity includes
RID, exact source commits, each frozen SDK/global/locks, publish recipe, helper hash and runner
image. Every cache hit rechecks tracked-clean source, receipt identity and binary
hash, then executes the producer's version command. Corrupt entries fail; they
cannot authorize using stale producers. Current binaries, proof results and
mutable fixtures are never cached.

The build transfers inputs to three fresh proof jobs per RID: `owners`,
`sources`, and `inspection-unpin`. The tar manifest binds the current commit,
RID, exact member set and hashes; extraction rejects links and unsafe paths and
preserves Unix executable modes. The full managed host output travels with its
runtime/dependency files. Historical source checkouts are recreated and checked
before their verified binaries are staged; Git worktree metadata is never
transferred. Preserve every original proof invocation, host pairing, version,
kill boundary and platform condition when moving steps between shards.

The proof matrix uses `max-parallel: 1` to pace live API work. Retained CI budget
observations showed concurrent owner/source proofs exhausting the available
installation budget, leaving later jobs with no requests at startup. Serialization
is also enforced across PR and main runs by the fixed `skillview-native-proof-api`
job concurrency group, with `queue: max` and `cancel-in-progress: false`. Pending
proofs queue instead of replacing each other (GitHub bounds this queue at 100).
This does not reserve quota or exclude other workflows/consumers. Preserve reset
evidence and use bounded, diagnosed retries when needed.

A single source job can also exhaust the budget left by an earlier job even
without overlap. Serial execution is pacing, not a quota reservation or an
automatic wait for a reset. Hosted runner acquisition can fail independently
of this queue; a cancellation with no assigned runner or steps proves nothing
about the product.

The pinned actionlint predates `queue`. Its narrowly anchored CI-file compatibility
exception is paired with offline positive/negative validation of the exact group,
`queue: max`, non-cancellation policy and absence of any extra queue keys. Remove
the exception when the pinned linter understands GitHub's field.
All twelve RID/shard jobs and their proof invocations remain required.
Evidence is retained per shard and
combined under the original per-RID artifact names. A completion receipt is
written/uploaded only after a whole shard succeeds. The existing per-RID AOT
check names now aggregate successful native builds, successful proof jobs and
all three exact completion receipts. Missing, skipped, failed or canceled proof
work cannot pass that gate. Receipts require the same run, commit, RID and shard;
an earlier successful attempt within that run is accepted for rerun-failed-jobs,
while future/invalid attempts are refused. Current job results remain required
even when earlier receipts exist.

Sources jobs prepare the same checksum-verified registry gh version before any
proof, and Linux pulls the exact registry execution image before spending API
requests on fixtures. Prerequisite failures remain failures; there is no alternate
tool/image or success fallback. `.github/scripts/proof_ci.py` retains an always-run,
bounded summary of failed step phases and existing HTTP/budget evidence. Explicit
rate-limit responses, generic HTTP refusals and prerequisite failures stay distinct.
A failed native step with no causal evidence remains unclassified; exhausted budget
alone does not prove why that step failed. This summary cannot create completion
receipts, turn a failure green, or replace the aggregate gate.

Focused offline checks:

```sh
node --test .github/scripts/ci-change-scope.test.js
python3 -m unittest discover -s .github/scripts -p test_native_proof_inputs.py
python3 -m unittest discover -s .github/scripts -p test_api_budget.py
python3 -m unittest discover -s .github/scripts -p test_proof_ci.py
```

## Diagnose and retry a native proof

Retain the exact commit, run, attempt and job IDs, original outcome, failed step,
bounded log excerpt and relevant artifact IDs. Check job annotations when a
cancelled job has no steps: hosted-runner acquisition can fail without producing
a log artifact. Do not relabel that cancellation as a passed proof or an API
failure.

Use the recorded failure to choose the next action:

| Evidence | Interpretation and next action |
| --- | --- |
| No assigned runner/steps; capacity or acquisition annotation | Infrastructure cancellation. Allow a reasonable backoff before retrying that job. |
| gh preparation or Docker preflight failed | Resolve the concrete prerequisite failure before repeating API-heavy fixtures. Preserve the original exit. |
| TCP connection refused, timeout or HTTP 5xx | Transport/service failure; retain the exact error and use bounded backoff. It is not evidence of exhausted quota. |
| Explicit HTTP 403/429 rate-limit response | Provider limit. Retain existing response/budget reset evidence and wait past that reset with a cooldown. Serialize affected source RIDs. |
| Generic HTTP 403 or incomplete HTTP evidence | Cause unknown until stronger evidence is retained. Do not infer invalid credentials or a quota failure from the status alone. |
| Failed proof assertion without a provider/prerequisite cause | Diagnose the assertion and its retained inputs before choosing a fix or retry. Keep native checks and expected outcomes intact. |

`native-ci-summary.json`, the existing `api-budget/*.json` observations and
launcher `launch.json`/bounded stderr can help locate the cause. A summary may
honestly say `unknown` even when a later inspection of a launcher artifact finds
an explicit provider error. Budget counts describe those observations; they do
not identify every consumer or guarantee the budget available to a later job.
Use retained observations rather than adding authentication or quota probes.

When a retry is justified, wait for the active attempt to settle and retry only
the affected job, one at a time. Let its dependent aggregate checks rerun and
inspect their actual results. Do not dispatch a fresh full run or restart an
active job to work around the queue. Repeated identical failures need further
diagnosis or a longer backoff, not an immediate rerun loop.

Keep original failed attempts and the successful retry's provenance. The final
verdict requires every expected native shard and its matching completion receipt,
plus successful aggregate gates on the intended commit. PR successes do not
replace main proofs; a successful App case does not establish extension or
whole-shard success. A documentation-only skip likewise makes no new native
validation claim.

## Frozen historical producer inputs

The native-input helper uses schema 4 (`native-producers-v4`). Each historical
producer is a pinned direct child of its original source commit. The five
servicing commits are retained by the `ci/historical-producers` branch, including
after a squash merge of the product branch. CI checks that the only differences
are the SDK in `global.json`, YamlDotNet 18.1.2, and regenerated NuGet locks.
The original source and saved-operation behavior remain the coverage baseline.
The current SDK is 11.0.101 and the historical producers use .NET 10 SDK
10.0.405 with runtime and Native AOT 10.0.16. CI verifies the selected SDK from
each checkout before planning and building.

A fresh clean locked App restore audits the complete direct and transitive
graph on every producer run, including cache hits. The restore retains the full
four-RID lock configuration. The build keeps the strict IL warning flags and
fails on any NuGet diagnostic. The former compiler exception was retired with
the SDK update. The parser servicing addresses
[GHSA-r5w3-c3gf-w53h](https://github.com/advisories/GHSA-r5w3-c3gf-w53h).

The cache key and source receipts bind the original and serviced commits, the
SDK and locks, the RID, the publish recipe and the verified binary bytes. The
audit evidence binds the current workflow run and commit and travels with the
artifact. Consumers verify it against independent tracked-clean checkouts.
The cache stores only producer binaries and source receipts. Each of the five
historical families and the existing twelve proof shards remain required.

Historical schema 1–3 GitHub-backed producers use the checksum-verified
minimum gh 2.102.0. Newer gh writes a repository ID that the historical
tracking writer drops during staging. Pair the historical producer with the
CLI it supported at the time. Current-product and standalone-unpin proofs
still exercise current gh, and the current validator retains repository-ID
equality. macOS CI builds and tests use the macos-26 ARM64 image.

The always-run native-build-receipts artifact retains the exact named per-family
audit stdout/stderr, publish stdout/stderr, command/exit/audit JSON and STOP JSON
leaves, including hidden paths. This preserves refused/default-audit and failed
publish evidence even when packaging native proof inputs is never reached. No
recursive HOME, configuration, package/cache, bin/obj or private payload path is
included by this receipt selection. Retention, permissions and failure semantics
are unchanged.
