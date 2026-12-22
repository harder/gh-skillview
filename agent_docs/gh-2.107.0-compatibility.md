# GitHub CLI 2.106–2.107 compatibility

[GitHub CLI 2.106.0](https://github.com/cli/cli/releases/tag/v2.106.0)
records the immutable GitHub repository ID in remote installs and refuses to
update a skill if a different repository now occupies the recorded slug.
It also sanitizes untrusted install and search output and looks up repository
visibility for install telemetry.
[2.106.1](https://github.com/cli/cli/releases/tag/v2.106.1) adds WordPress Studio
(`wp-studio`).
The `internal/skills` and `pkg/cmd/skills` trees are identical between 2.106.1
and [2.107.0](https://github.com/cli/cli/releases/tag/v2.107.0). The latter
reorganizes the bundled `gh` skill and adds `repo-hillclimb`; these are skills
users can browse or install through the existing flows.

The moved-branch contract failed because a remote install includes
`metadata.github-repo-id` and gh's local materialization of the recorded tree
omits it. Exact update now checks the original repository identity and removes
the ID from the transient authored-content comparison. The existing raw
fingerprint still detects concurrent edits, and the saved comparison hash keeps
its existing inputs. Saved revision preparation independently verifies a
recorded repository ID and carries it forward during metadata rebinding.

WordPress Studio uses the shared project `.agents/skills` root and user
`.studio/skills`. That install selector requires gh 2.106.1 or newer.
The supported minimum remains 2.102.0, and the current native proof host is
2.107.0. The new SHA-256 repository creation option in 2.107.0 does not
establish a complete SHA-256 skill tracking contract. SkillView's immutable
tree verification still uses the supported 40-character Git object IDs.
