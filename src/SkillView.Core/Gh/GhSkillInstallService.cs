using System.Collections.Immutable;
using SkillView.Diagnostics;
using SkillView.Gh.Models;
using SkillView.Logging;
using SkillView.Subprocess;
using SkillView.Maintenance;

namespace SkillView.Gh;

/// Wraps `gh skill install`. SkillView requires gh ≥ 2.102.0, so every flag it
/// emits (`--all`, `--allow-hidden-dirs`, `--upstream`, `--agent` repeatable,
/// `--from-local`, `--scope`, `--dir`, `--pin`, `--force`) is guaranteed to
/// exist — there is no per-flag capability gating. A custom directory maps to
/// gh's `--dir` (gh has no `--path`).
public sealed class GhSkillInstallService
{
    internal const string WordPressStudioAgent = "wp-studio";
    private static readonly SemVer WordPressStudioMinimumVersion = new(2, 106, 1);
    private readonly ProcessRunner _runner;
    private readonly Logger _logger;

    public GhSkillInstallService(ProcessRunner runner, Logger logger)
    {
        _runner = runner;
        _logger = logger;
    }

    internal ProcessRunner CaptureContext() =>
        _runner.WithContext(_runner.EffectiveWorkingDirectory, new Dictionary<string, string>());

    internal static bool SupportsWordPressStudio(string? version) =>
        GhBinaryLocator.SatisfiesVersion(version, WordPressStudioMinimumVersion);

    public sealed record Options(
        IReadOnlyList<string>? Agents = null,
        string? Scope = null,
        string? Path = null,
        string? Version = null,
        bool Pin = false,
        bool Overwrite = false,
        bool Upstream = false,
        bool AllowHiddenDirs = false,
        bool FromLocal = false,
        bool All = false,
        IReadOnlyDictionary<string, string>? ProcessEnvironment = null,
        string? WorkingDirectory = null)
    {
        // UI review binding can only restrict admission. It never replaces a guard.
        internal IReadOnlyList<string>? ReviewedDestinations { get; init; }
        internal string? ReviewedContext { get; init; }
        internal SkillView.Inventory.Models.SkillSourceIdentity? NavigationSource { get; init; }
    }

    public async Task<InstallResult> InstallAsync(
        string ghPath,
        string repo,
        string? skillName,
        Options? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new Options();
        IReadOnlyList<string> args = [];
        InstallNavigationEvidence? navigation = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            options = options with { WorkingDirectory = System.IO.Path.GetFullPath(options.WorkingDirectory ?? _runner.EffectiveWorkingDirectory) };
            args = BuildArgs(repo, skillName, options);
            var mutates = options.All || !string.IsNullOrEmpty(skillName);
            if (mutates && options.Agents?.Contains(WordPressStudioAgent, StringComparer.OrdinalIgnoreCase) == true)
            {
                var version = await new GhBinaryLocator(_runner, _logger).GetVersionAsync(ghPath, cancellationToken).ConfigureAwait(false);
                if (!SupportsWordPressStudio(version))
                    throw new IOException("Selecting WordPress Studio requires GitHub CLI 2.106.1 or newer.");
            }
            var destinations = mutates ? await GhPlacementCatalog.DestinationsAsync(options, _runner, cancellationToken).ConfigureAwait(false) : [];
            if (options.ReviewedDestinations is { } reviewed && (!destinations.SequenceEqual(reviewed, StringComparer.Ordinal)
                || options.ReviewedContext != InstallNavigationEvidence.Context(_runner)))
                throw new IOException("The reviewed placement or installation context changed; reopen placement review before installing.");
            var context = mutates ? GhInstallOwnershipGuard.Capture(destinations, _runner, options, _logger, cancellationToken) : null;
            if (options.All && context?.NeedsManagedSelectors(destinations) == true)
                throw new IOException("Installing --all beside managed resources requires an immutable staged maintenance plan; install exact named skills individually.");
            if (mutates) GhInstallOwnershipGuard.RequireVacantForceDestinations(destinations, options, cancellationToken);
            IReadOnlyList<string>? resolvedSelectors = null;
            string? registryHome = null;
            System.Collections.Immutable.ImmutableDictionary<string, GhSharedLockGuard.Record>? capturedRegistry = null;
            if (options.FromLocal && mutates && (context?.Claims.IsEmpty == false || context?.NeedsManagedSelectors(destinations) == true))
            {
                var listing = await ListRepoSkillsAsync(ghPath, repo, allowHiddenDirs: options.AllowHiddenDirs,
                    cancellationToken: cancellationToken, processEnvironment: options.ProcessEnvironment,
                    workingDirectory: options.WorkingDirectory, fromLocal: true).ConfigureAwait(false);
                if (!listing.Succeeded) throw new IOException("Cannot establish local install selectors: " + listing.ErrorMessage);
                resolvedSelectors = ResolveWriteSelectors(listing.Skills, skillName, options.All);
                if (resolvedSelectors.Count == 0) throw new IOException("The exact local materialization names are unresolved; no write was admitted.");
            }
            if (!options.FromLocal && (options.All || !string.IsNullOrEmpty(skillName)))
            {
                var home = _runner.GetEffectiveEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME", options.ProcessEnvironment);
                if (!string.IsNullOrEmpty(home)) home = System.IO.Path.GetFullPath(home, options.WorkingDirectory);
                var records = GhSharedLockGuard.ValidateCurrent(cancellationToken, home);
                registryHome = home;
                capturedRegistry = records;
                if (!records.IsEmpty || context?.Claims.IsEmpty == false || context?.NeedsManagedSelectors(destinations) == true)
                {
                    if (skillName is { } direct && records.ContainsKey(direct.Split('@')[0]))
                        throw new IOException("An existing shared selector would be replaced. Use update or a coordinated maintenance plan before reinstalling.");
                    IReadOnlyList<string> selectors;
                    if (options.Upstream)
                        throw new IOException("Upstream import with existing shared records requires a coordinated maintenance plan.");
                    var requested = skillName;
                    var version = options.Version;
                    if (requested?.LastIndexOf('@') is >= 0 and var at)
                    { version ??= requested[(at + 1)..]; requested = requested[..at]; }
                    var listing = await ListRepoSkillsAsync(ghPath, repo, version, options.AllowHiddenDirs, cancellationToken,
                        options.ProcessEnvironment, options.WorkingDirectory).ConfigureAwait(false);
                    if (!listing.Succeeded) throw new IOException("Cannot establish install selectors before writing shared records: " + listing.ErrorMessage);
                    // Exact paths may resolve an authored name different from
                    // their leaf. Do not guess that name from the path.
                    selectors = ResolveWriteSelectors(listing.Skills, requested, options.All);
                    resolvedSelectors = selectors;
                    if (selectors.Count == 0 || selectors.Any(records.ContainsKey))
                        throw new IOException("An existing shared selector would be replaced. Use update or a coordinated maintenance plan before reinstalling.");
                }
            }
            if (mutates)
            {
                var latestDestinations = await GhPlacementCatalog.DestinationsAsync(options, _runner, cancellationToken).ConfigureAwait(false);
                if (!destinations.SequenceEqual(latestDestinations, StringComparer.Ordinal))
                    throw new IOException("Installation destinations changed during preparation; refresh before installing.");
                var latestContext = GhInstallOwnershipGuard.Capture(destinations, _runner, options, _logger, cancellationToken);
                if (options.All && latestContext.NeedsManagedSelectors(destinations))
                    throw new IOException("Installing --all beside managed resources requires an immutable staged maintenance plan; install exact named skills individually.");
                GhInstallOwnershipGuard.ValidateUnchanged(context!, cancellationToken);
                GhInstallOwnershipGuard.Validate(context!, destinations, resolvedSelectors, cancellationToken);
                GhInstallOwnershipGuard.Validate(latestContext, destinations, resolvedSelectors, cancellationToken);
                // No discovery await may separate these checks from launch.
                if (capturedRegistry is not null)
                {
                    var current = GhSharedLockGuard.ValidateCurrent(cancellationToken, registryHome);
                    if (current.Keys.Except(capturedRegistry.Keys, StringComparer.Ordinal).Any())
                        throw new IOException("Shared records changed during install preparation; refresh before installing.");
                }
                GhInstallOwnershipGuard.RequireVacantForceDestinations(destinations, options, cancellationToken);
                navigation = InstallNavigationEvidence.Capture(options, destinations, _runner);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return InstallResult.Failure(repo, skillName, options.Version, 130, "Canceled before install admission.", args)
            with
            { Attempt = InstallAttemptOutcome.CanceledBeforeStart };
        }
        catch (Exception ex)
        {
            return InstallResult.Failure(repo, skillName, options.Version, 2, ex.Message, args)
            with
            { Attempt = InstallAttemptOutcome.RefusedPreflight };
        }
        // Vacancy admits only ordinary fresh-install authority. Do not let a
        // target appearing after the final observation receive --force.
        // CLI force intent stays in ParsedInstallArgs; CommandLine is effective.
        if (options.Overwrite) args = BuildArgs(repo, skillName, options with { Overwrite = false });
        SkillView.Subprocess.ProcessResult result;
        try
        {
            result = await _runner.RunInstallAsync(ghPath, args, options.WorkingDirectory,
                cancellationToken, options.ProcessEnvironment).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Transport/lifecycle faults are not evidence that no child ran.
            return InstallResult.Failure(repo, skillName, options.Version, -1, ex.Message, args)
                with
            { CancellationRequested = cancellationToken.IsCancellationRequested };
        }
        var attempt = result.StartState switch
        {
            ProcessStartState.NotStarted => result.Cancelled ? InstallAttemptOutcome.CanceledBeforeStart : InstallAttemptOutcome.StartFailed,
            ProcessStartState.Started => result.Cancelled ? InstallAttemptOutcome.ChildCanceled
                : result.Succeeded ? InstallAttemptOutcome.Succeeded : InstallAttemptOutcome.ChildFailed,
            _ => InstallAttemptOutcome.Unknown,
        };
        if (!result.Succeeded)
            _logger.Warn("gh.skill.install", $"exit={result.ExitCode} err={Logger.ErrorSnippet(result.StdErr)}");
        return new InstallResult
        {
            Repo = repo,
            SkillName = skillName,
            Version = options.Version,
            Succeeded = result.Succeeded,
            Attempt = attempt,
            ChildDrained = result.ChildDrained,
            StdOutTruncated = result.StdOutTruncated,
            StdErrTruncated = result.StdErrTruncated,
            ReadOnlyDiscovery = !options.All && string.IsNullOrEmpty(skillName),
            ExitCode = result.ExitCode,
            StdOut = result.StdOut,
            StdErr = result.StdErr,
            ErrorMessage = result.Succeeded ? null : result.StdErr.Trim(),
            CommandLine = args,
            Navigation = result.Succeeded ? navigation : null,
        };
    }

    public async Task<InstallAttemptSummary> InstallBatchAsync(string ghPath, string repo,
        InstallPlan plan, Options options, CancellationToken token = default)
    {
        if (plan.UseAll)
            return InstallAttemptSummary.Single(await InstallAsync(ghPath, repo, null,
                options with { All = true }, token).ConfigureAwait(false));
        var results = new List<InstallResult>();
        var remainingOutput = InstallAttemptSummary.MaxBatchOutputCharacters;
        for (var index = 0; index < plan.SkillNames.Length; index++)
        {
            if (token.IsCancellationRequested)
                return new(results.ToArray(), plan.SkillNames.Skip(index).ToArray(), CancellationRequested: true);
            var result = await InstallAsync(ghPath, repo, plan.SkillNames[index], options with { All = false }, token).ConfigureAwait(false);
            results.Add(InstallAttemptSummary.Retain(result, ref remainingOutput));
            // Never resubmit an earlier success or widen a failed selection.
            if (!result.Succeeded)
                return new(results.ToArray(), plan.SkillNames.Skip(index + 1).ToArray());
        }
        return new(results.ToArray(), []);
    }

    /// Discover the skills a repository offers without installing anything.
    /// Runs `gh skill install <repo>` with no skill name and no `--all`; in a
    /// non-interactive context (stdout is captured, so gh sees a non-TTY) gh
    /// ≥ 2.95.0 lists the discovered skills as tab-separated rows instead of
    /// erroring (cli/cli#13548). The repo is the only thing installed-from, but
    /// nothing is written to disk — this is a read-only discovery call.
    public async Task<RepoSkillListing> ListRepoSkillsAsync(
        string ghPath,
        string repo,
        string? version = null,
        bool allowHiddenDirs = false,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? processEnvironment = null,
        string? workingDirectory = null,
        bool fromLocal = false)
    {
        var args = BuildListArgs(repo, version, allowHiddenDirs, fromLocal);
        var result = await _runner.RunAsync(ghPath, args, cancellationToken: cancellationToken,
            environment: processEnvironment, workingDirectory: workingDirectory).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            _logger.Warn("gh.skill.install.list", $"exit={result.ExitCode} err={Logger.ErrorSnippet(result.StdErr)}");
            return RepoSkillListing.Failure(repo, version, result.ExitCode, result.StdErr.Trim(), args);
        }

        if (result.StdOutTruncated || result.StdErrTruncated || !IsCompleteListing(result.StdOut))
            return RepoSkillListing.Failure(repo, version, 2, "Repository discovery is truncated or schema-incomplete; no write was admitted.", args);

        var skills = ParseRepoSkillListing(result.StdOut);
        _logger.Info("gh.skill.install.list", $"{repo} → {skills.Length} skill(s) discovered");
        return new RepoSkillListing
        {
            Repo = repo,
            Version = version,
            Skills = skills,
            Succeeded = true,
            ExitCode = 0,
            ErrorMessage = null,
            CommandLine = args,
        };
    }

    internal static IReadOnlyList<string> BuildListArgs(
        string repo,
        string? version,
        bool allowHiddenDirs,
        bool fromLocal = false)
    {
        // Deliberately no skill name and no `--all`: that combination triggers
        // gh's non-interactive "list available skills" path (cli/cli#13548).
        var args = new List<string> { "skill", "install" };
        if (fromLocal) args.Add("--from-local");
        if (allowHiddenDirs)
        {
            args.Add("--allow-hidden-dirs");
        }
        if (!string.IsNullOrEmpty(version))
        {
            args.Add($"--pin={version}");
        }
        // Repository names can come from search results. Keep them after the
        // option terminator so a flag-like result cannot change gh's behavior.
        args.Add("--");
        args.Add(repo);
        return args;
    }

    private static bool IsCompleteListing(string text)
    {
        var rows = text.Replace("\r\n", "\n").Split('\n').Where(line => !string.IsNullOrWhiteSpace(line)).Take(4097).ToArray();
        return rows.Length <= 4096 && rows.All(row => row.Contains('\t')
            && NormalizeSkillName(row[..row.IndexOf('\t')].Trim()).Split('/').All(part => part.Length > 0
                && part is not ("." or "..") && !part.Any(char.IsWhiteSpace) && !part.Any(char.IsControl) && !part.Contains('\\')));
    }

    internal static IReadOnlyList<string> ResolveWriteSelectors(ImmutableArray<RepoSkill> skills, string? requested, bool all)
    {
        var exact = skills.Where(skill => skill.Name == requested).ToArray();
        var bare = skills.Where(skill => skill.Name.Split('/')[^1] == requested).ToArray();
        return all ? skills.Select(skill => skill.Name).ToArray()
            : exact.Length == 1 ? [exact[0].Name]
            : bare.Length == 1 ? [bare[0].Name] : [];
    }

    /// Parse the tab-separated `SKILL\tDESCRIPTION` rows gh emits when the
    /// install picker is rendered to a pipe (cli/cli#13548). Tolerant by
    /// design: blank lines are skipped, a `name`-only line (no tab) keeps an
    /// empty description, and an optional `SKILL`/`NAME` header row is dropped.
    internal static ImmutableArray<RepoSkill> ParseRepoSkillListing(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return ImmutableArray<RepoSkill>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<RepoSkill>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lines = stdout.Replace("\r\n", "\n").Split('\n');
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.Length == 0)
            {
                continue;
            }

            var tab = line.IndexOf('\t');
            var name = NormalizeSkillName((tab >= 0 ? line[..tab] : line).Trim());
            var description = tab >= 0 ? line[(tab + 1)..].Trim() : string.Empty;
            if (name.Length == 0)
            {
                continue;
            }

            // Drop a header row if gh ever emits one in TTY-table mode.
            if (description.Length > 0
                && (name.Equals("SKILL", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("NAME", StringComparison.OrdinalIgnoreCase))
                && (description.Equals("DESCRIPTION", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (seen.Add(name))
            {
                builder.Add(new RepoSkill(name, description));
            }
        }

        return builder.ToImmutable();
    }

    /// gh prefixes each listed skill with its namespace in brackets, e.g.
    /// `[root] code-review` or `[monalisa] code-review`. The bracket tag is
    /// display decoration, not part of the installable argument: root-namespace
    /// skills install by bare name, others as `namespace/name`. Strip the tag so
    /// the picker shows clean names and per-name (subset) installs actually
    /// resolve. Input without a leading `[ns] ` tag is returned unchanged.
    internal static string NormalizeSkillName(string raw)
    {
        if (raw.Length < 2 || raw[0] != '[')
        {
            return raw;
        }

        var close = raw.IndexOf(']');
        if (close < 1)
        {
            return raw;
        }

        var ns = raw[1..close].Trim();
        var rest = raw[(close + 1)..].Trim();
        if (rest.Length == 0)
        {
            return raw;
        }

        return ns.Length == 0 || ns.Equals("root", StringComparison.OrdinalIgnoreCase)
            ? rest
            : $"{ns}/{rest}";
    }

    /// How to install a chosen subset of a repo's discovered skills. When the
    /// user keeps every discovered skill checked, a single `--all` install is
    /// cheaper and matches the existing install-all path; otherwise each
    /// selected skill is installed by name.
    public readonly record struct InstallPlan(bool UseAll, ImmutableArray<string> SkillNames)
    {
        public bool IsEmpty => !UseAll && SkillNames.IsDefaultOrEmpty;
    }

    /// Pure: map (all discovered skills, set of checked names) to an
    /// <see cref="InstallPlan"/>. Selecting every skill collapses to `--all`.
    public static InstallPlan BuildInstallPlan(
        IReadOnlyList<RepoSkill> discovered,
        IReadOnlyCollection<string> selectedNames)
    {
        var selected = discovered
            .Where(s => selectedNames.Contains(s.Name))
            .Select(s => s.Name)
            .ToImmutableArray();

        if (selected.Length > 0 && selected.Length == discovered.Count)
        {
            return new InstallPlan(UseAll: true, ImmutableArray<string>.Empty);
        }

        return new InstallPlan(UseAll: false, selected);
    }

    internal static IReadOnlyList<string> BuildArgs(
        string repo,
        string? skillName,
        Options options)
    {
        if (options.Pin && string.IsNullOrWhiteSpace(options.Version))
        {
            throw new ArgumentException("Pin requires a version ref", nameof(options));
        }
        // gh accepts @VERSION only on a skill selector. Installing an entire
        // repository at a ref must use --pin instead.
        var effectivePin = options.Pin || (!string.IsNullOrEmpty(options.Version) && string.IsNullOrEmpty(skillName));
        var args = new List<string> { "skill", "install" };

        // `gh skill install <repo> --all` installs every discovered skill
        // without prompting (gh 2.94.0, cli/cli#13471). Mutually exclusive
        // with a skill-name argument; callers pass one or the other.
        if (options.All)
        {
            args.Add("--all");
        }

        if (options.Agents is { Count: > 0 } agents)
        {
            foreach (var agent in agents)
            {
                if (string.IsNullOrWhiteSpace(agent)) continue;
                args.Add("--agent");
                args.Add(agent);
            }
        }

        // --dir owns placement. In particular, SkillView's UI "custom" scope
        // is not a valid gh --scope value (gh accepts only project/user).
        if (string.IsNullOrEmpty(options.Path) && !string.IsNullOrEmpty(options.Scope))
        {
            args.Add("--scope");
            args.Add(options.Scope);
        }

        if (!string.IsNullOrEmpty(options.Path))
        {
            // gh's custom-directory flag is `--dir` (it has no `--path`).
            args.Add("--dir");
            args.Add(options.Path);
        }

        if (effectivePin)
        {
            // --pin takes a ref value. Use the equals form so it cannot
            // consume the later `--` option boundary as that value.
            args.Add($"--pin={options.Version}");
        }

        if (options.Overwrite)
        {
            args.Add("--force");
        }

        if (options.Upstream)
        {
            args.Add("--upstream");
        }

        if (options.AllowHiddenDirs)
        {
            args.Add("--allow-hidden-dirs");
        }

        if (options.FromLocal)
        {
            args.Add("--from-local");
        }

        // The repository and skill selector can originate from search results.
        // gh 2.102.0 fixed this same option-injection boundary in its own
        // interactive search flow. Place all trusted flags first, then `--`
        // before the untrusted positional arguments.
        args.Add("--");
        args.Add(repo);
        if (!string.IsNullOrEmpty(skillName))
        {
            args.Add(string.IsNullOrEmpty(options.Version) || effectivePin
                ? skillName : $"{skillName}@{options.Version}");
        }

        return args;
    }
}
