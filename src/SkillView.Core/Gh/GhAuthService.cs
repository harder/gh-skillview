using SkillView.Logging;
using SkillView.Subprocess;

namespace SkillView.Gh;

/// Runs `gh auth status` and parses the result. Never stores tokens — auth
/// state lives inside `gh`.
public sealed class GhAuthService
{
    private readonly ProcessRunner _runner;
    private readonly Logger _logger;

    public GhAuthService(ProcessRunner runner, Logger logger)
    {
        _runner = runner;
        _logger = logger;
    }

    public async Task<GhAuthStatus> GetStatusAsync(string ghPath, CancellationToken cancellationToken = default)
    {
        var result = await _runner
            .RunAsync(ghPath, new[] { "auth", "status" }, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var status = GhAuthStatusParser.Parse(result.StdOut, result.StdErr, result.ExitCode);
        // Doctor displays the parsed identity on request. Persistent diagnostics
        // only need the outcome of the check.
        _logger.Info("auth", status.LoggedIn
            ? "GitHub CLI authenticated"
            : "no active GitHub CLI authentication confirmed");
        return status;
    }
}
