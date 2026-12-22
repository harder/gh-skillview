using SkillView.Gh;
using SkillView.Logging;
using SkillView.Subprocess;
using Xunit;

namespace SkillView.Tests.Gh;

public sealed class GhAuthServiceTests
{
    [Fact]
    public async Task AuthCheckKeepsIdentityAvailableWithoutWritingItToDebugLogs()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The fake GitHub CLI uses a POSIX shell.");
            return;
        }
        var root = Directory.CreateTempSubdirectory("skillview-auth-log-test-");
        try
        {
            const string host = "git.private.example";
            const string account = "private-account";
            const string outputMarker = "private-output-detail";
            var executable = Path.Combine(root.FullName, "gh");
            await File.WriteAllTextAsync(executable,
                $"#!/bin/sh\nprintf '%s\\n' 'Logged in to {host} account {account} (keyring)'\nprintf '%s\\n' '{outputMarker}' >&2\n",
                TestContext.Current.CancellationToken);
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var logger = new Logger(LogLevel.Debug);
            var logDirectory = Path.Combine(root.FullName, "logs");
            using (var sink = new FileLogSink(logDirectory))
            {
                sink.Attach(logger);
                var service = new GhAuthService(new ProcessRunner(logger), logger);
                var status = await service.GetStatusAsync(executable, TestContext.Current.CancellationToken);
                Assert.True(status.LoggedIn);
                Assert.Equal(host, status.ActiveHost);
                Assert.Equal(account, status.Account);
            }

            var log = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(logDirectory, "*.log")),
                TestContext.Current.CancellationToken);
            Assert.Contains("GitHub CLI authenticated", log);
            Assert.Contains("auth status", log);
            Assert.DoesNotContain(host, log);
            Assert.DoesNotContain(account, log);
            Assert.DoesNotContain(outputMarker, log);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
