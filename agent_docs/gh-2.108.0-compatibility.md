# GitHub CLI 2.108.0 compatibility

The review starts after [2.105.0](https://github.com/cli/cli/releases/tag/v2.105.0).
It covers all four stable releases through 2.108.0.

| Release | Skill changes and SkillView impact |
| --- | --- |
| [2.106.0](https://github.com/cli/cli/releases/tag/v2.106.0) | Remote installs record the immutable GitHub repository ID. Updates refuse a replacement repository at the same slug. Install and search also sanitize remote text for terminal output. SkillView verifies and preserves the ID and excludes it from its transient installed-content comparison. This fixes the moved-branch contract while preserving detection of authored edits. |
| [2.106.1](https://github.com/cli/cli/releases/tag/v2.106.1) | Adds WordPress Studio. SkillView recognizes `wp-studio`, uses the shared project skills root and the user `.studio/skills` directory, and checks the installed CLI version when this destination is selected. |
| [2.107.0](https://github.com/cli/cli/releases/tag/v2.107.0) | The skill command implementation is identical to 2.106.1. The bundled `gh` skill moves reference material into separate files and the repository adds the `repo-hillclimb` skill. They work through ordinary browsing and install. The SHA-256 repository creation option is outside SkillView’s current 40-character recorded Git object contract. |
| [2.108.0](https://github.com/cli/cli/releases/tag/v2.108.0) | Remote installs combine repository and revision lookup with GraphQL, reuse an independently matched HEAD tree, fetch files in bounded batches, and record successful bulk installs in one locked registry write. The same arguments, metadata and lockfile schema still apply. |

The [2.107.0 to 2.108.0 source comparison](https://github.com/cli/cli/compare/v2.107.0...v2.108.0)
contains 41 commits spanning the installer, credential defaults and refresh,
extension and Codespaces fixes, event support, docs and dependencies.
[The skill install change](https://github.com/cli/cli/pull/15365) affects
discovery, frontmatter parsing, payload writing and lockfile persistence.
Repository/ref lookup now uses GraphQL. Blob fetching has a raw REST fallback
for binary or unsuitable GraphQL payloads, and install attempts can leave
partial results. The existing SkillView argv, placement and owner admission
checks still apply. Immutable-tree staging in a saved revision continues to
use the independently checked tree and blob protocol from the [gh contracts](contracts-gh.md).

Upstream reports that the new GraphQL lookup can reject a signed-out install
even from a public repository. The upstream maintainers closed the report
and kept the GraphQL path. SkillView delegates sign-in to `gh auth login`.
Installed inventory and local sources retain their existing local paths.
[Upstream report](https://github.com/cli/cli/issues/15374)

The CLI repository added `bug-agent-readiness` in 2.106.0 and
`repo-hillclimb` in 2.107.0 under `.github/skills/`. Users can inspect these
repository skills by explicit path. The ordinary bulk install from `cli/cli`
selects the two skills under `skills/`.

All 49 agent IDs match the SkillView placement catalog. The 2.108.0 command
help matches 2.107.0 for search, preview, install, list, update and remove
flags and JSON field selection. The bulk install contract exercises the normal
SkillView service with the pinned `cli/cli` release. It checks the two payloads,
the bundled reference file, list results and each schema-3 owner record.

New GitHub CLI logins prefer expiring credentials. GitHub CLI handles
credential storage and refresh, including protecting an in-flight refresh
exchange. SkillView keeps the bounded child lifecycle and uses the parsed
status for Doctor. The text output retains the CLI exit code for failed auth
checks. JSON mode can return zero even when a host's auth check fails.
SkillView logs the authentication outcome without the account or host.
See [the authentication change](https://github.com/cli/cli/pull/15108)
and [the refresh lifecycle change](https://github.com/cli/cli/pull/15360).
The preceding releases made logout revoke the selected token, improved token
refresh error reporting and checked credential storage before starting a
refresh. SkillView delegates the authentication lifecycle to GitHub CLI.

The 2.108.0 advisories cover extension upgrades and Codespaces file copying.
2.108.0 is the recommended host and the current checksum-verified CI proof
tool. The supported minimum remains 2.102.0 for SkillView's skill operations.
The pull-request comment event is part of GitHub's account-gated Event Streams
preview and has no role in the skill adapters. See
[the 2.108.0 release notes](https://github.com/cli/cli/releases/tag/v2.108.0).

## Local verification

All 20 live contracts passed with both 2.102.0 and 2.108.0, including the
bulk pinned install. The moved-branch regression passed separately on 2.106.0
and 2.106.1. Both Linux x64 Native AOT builds passed with strict trimming
checks. The standalone binary reported each CLI version from `PATH`, and
`gh skillview doctor --json` selected the invoking 2.108.0 binary with
2.102.0 first on `PATH`.
