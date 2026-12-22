# Testing and dependency contracts

Read these contracts before changing this subsystem. See [the guide index](README.md)
for related workflows and [AGENTS.md](../AGENTS.md) for repository-wide rules.

- Mutating CLI fixtures must isolate HOME/USERPROFILE, state and CWD, and
  neutralize inherited Git redirection. Use explicit private GIT_DIR/WORK_TREE/
  COMMON_DIR and GIT_CONFIG_COUNT=0, or strip inherited GIT_* before configuring
  a dedicated private redirected-worktree fixture.

- Native placement capture retries the entire walk from the filesystem root.
  Keep its targeted churn fixtures beside the test assembly, outside shared
  temporary-directory ancestors changed by parallel fixtures. An earlier ancestor
  can consume the same four-attempt budget before a named-child hook is reached;
  preserve the exact targeted-hook assertions and the separate earlier-ancestor
  regression. Failure diagnostics must retain the final native refusal reason.

- Current package compatibility: SkillView is pinned to Terminal.Gui `2.5.1-develop.183`
  and Terminal.Gui.Editor `2.5.8-develop.7`. Test projects use `Microsoft.NET.Test.Sdk` `18.13.0`, `xunit.v3`
  `4.0.4`, and `xunit.runner.visualstudio` `4.0.2`. The compatible Microsoft Testing Platform
  components are explicitly serviced at `2.5.3`, and test-only BCL async interfaces at `10.0.16`. If tests fail to compile on
  missing `TestContext`, rerun `dotnet restore` so stale xUnit 2.x assets are
  replaced. `tests/SkillView.Tests/Build/PackageReferenceTests.cs` and
  `CliDispatcherHelpTests.VersionFlag_IncludesTerminalGuiVersion` hardcode the
  exact Terminal.Gui version string — update both alongside any bump.

- `global.json` selects `Microsoft.Testing.Platform` for xunit 4. Pass
  `--project` for a specific project and use xunit's MTP-native
  `--filter-namespace`/`--filter-class`/`--filter-trait` options for filtered
  runs. For an exact method, use `--filter-query
  "/*/Namespace/Class/Method"`. `--filter-method`, older single-dash xunit
  flags, and `--treenode-filter` can silently select zero tests here. See
  `agent_docs/running-tests.md` for examples.

- `src/SkillView.Core/SkillView.Core.csproj` owns the default
  `TerminalGuiVersion` property. Keep the `PackageReference` on
  `Version="$(TerminalGuiVersion)"` so CI can override it via MSBuild without
  editing source.
  Core also explicitly services nine Terminal.Gui runtime dependency roots
  (Markdig, Microsoft.Extensions, System.IO.Abstractions, and TextMateSharp). Review those
  overrides together with all six lock files and the four native AOT targets;
  see `agent_docs/dependency-refresh-2026-11.md` (the October guide is historical).

- CI's standalone AOT smoke publish now promotes `IL2026`, `IL3050`, and
  `IL3053` to errors for `SkillView.App`; keep the gh extension's project-level
  suppression local until that host gets its separate re-evaluation.

- Terminal.Gui 2.5.x `Application.InstanceCreated`/`InstanceDisposed` subscribers
  are thread-local. Async app-owned task draining can resume teardown on another
  thread, so facade notifications cannot prove disposal after an awaited run.
  Observe the exact instance's `InitializedChanged(false)` notification (emitted
  by Dispose after state/driver cleanup), keep the identity assertion, and verify
  uninitialized state plus released Driver/MainThreadId at RunAsync return.
  Unsubscribe instance/session handlers in finally; do not leave facade handlers
  on an abandoned creation thread. Use held-work gates and a dedicated UI thread
  for deterministic drain handoffs rather than sleeps or repeated runs.

- Seeded ANSI repeated-key tests must verify every selection/focus transition and
  paint both boundary states. Send each direction as one repeat burst and gate
  direction/quit on actual draw completion; avoid imposing a many-paint throughput
  quota through an unrelated event-loop watchdog. Keep the watchdog and exact
  counts/boundary assertions. Isolate startup History via the existing app-owned
  loader seam, and record the quit-request time separately from total teardown.

- The exact Terminal.Gui/Editor prerelease pair is an explicit maintainer-approved
  exception to the stable-only dependency default. Never float `develop` or select
  a preview by version order alone: the older `2.6.0-develop.61` is not the chosen
  published stream. Stable Terminal.Gui `2.6.0` requires Microsoft.Extensions
  `11.0.0` or newer, which conflicts with the current `10.0.16` servicing
  graph. Preserve real-package Markdown partial/full styled-grid,
  Unicode, raw Editor document/selection/read-only, owned modal and teardown tests.
- Current products use SDK `10.0.404` and runtime/AOT/linker `10.0.15`. Frozen
  native producers retain their own exact SDKs (`10.0.402` or `10.0.113`) and
  immutable globals/locks. Verify the actual SDK in each source CWD, and bind
  source SDK/global/lock hashes separately from current tools in schema-3 receipts.
  A historical audit failure is a real gate failure. The sole owner-approved
  compiler13/high/GHSA-p3jp-9v83-76w9 exception is fixed in the native-input helper's
  five-source disposition data and requires a fresh complete default audit before
  accepting/building historical tools. No other suppression or source rewrite is
  authorized. Current/release packages remain fully audited at14+; see the CI
  runtime guide for exact guards and current-run evidence boundaries.

- The privileged registry restore/retirement launcher executes already-built
  binaries in the current SDK `10.0.404` container. Its execution image is separate
  from frozen producer SDK selection and must not rewrite historical globals or
  locks. Microsoft does not publish the former `10.0.113` container tag.

- Regenerate SDK/compiler/linker locks in a private `NUGET_PACKAGES` directory
  against the intended official feed. A shared cache can contain distro packages
  from `/usr/lib/dotnet/library-packs` with the same version and different bytes or
  dependency metadata. A warm-cache locked restore is insufficient evidence;
  verify the regenerated locks against the private official-source cache and CI.
