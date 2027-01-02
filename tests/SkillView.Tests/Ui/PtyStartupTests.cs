using System.Diagnostics;
using System.Runtime.InteropServices;
using SkillView.Logging;
using SkillView.Maintenance;
using Xunit;

namespace SkillView.Tests.Ui;

[Trait("Category", "PTY")]
public sealed class PtyStartupTests
{
    private static bool ShouldRun =>
        string.Equals(
            System.Environment.GetEnvironmentVariable("SKILLVIEW_PTY_TESTS"),
            "true",
            StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void BuiltBinary_StartsInsidePty_AndEscapeThenCtrlQQuits()
    {
        if (!ShouldRun)
        {
            return;
        }

        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            return;
        }

        var scriptPath = "/usr/bin/script";
        Assert.True(File.Exists(scriptPath), "PTY tests require /usr/bin/script.");

        var binaryPath = ResolveBuiltBinaryPath();
        Assert.True(File.Exists(binaryPath), $"Built binary not found: {binaryPath}");

        var root = Directory.CreateTempSubdirectory("skillview-pty-");
        var fixture = SkillUpdateCoordinator.CreateStagingEnvironment(root.FullName);
        var transcriptPath = Path.Combine(root.FullName, "typescript.out");

        var startInfo = new ProcessStartInfo
        {
            FileName = scriptPath,
            WorkingDirectory = root.FullName,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("-q");
        if (OperatingSystem.IsLinux())
        {
            // util-linux script takes a shell command and a separate transcript path.
            startInfo.ArgumentList.Add("--return");
            startInfo.ArgumentList.Add("--command");
            startInfo.ArgumentList.Add("stty rows 40 cols 120; exec \"$SKILLVIEW_PTY_BINARY\" --debug");
            startInfo.ArgumentList.Add(transcriptPath);
            startInfo.Environment["SKILLVIEW_PTY_BINARY"] = binaryPath;
        }
        else
        {
            startInfo.ArgumentList.Add(transcriptPath);
            startInfo.ArgumentList.Add(binaryPath);
            startInfo.ArgumentList.Add("--debug");
        }

        foreach (var (name, value) in fixture)
            startInfo.Environment[name] = value;
        foreach (var name in startInfo.Environment.Keys.Where(name => name.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            startInfo.Environment.Remove(name);
        startInfo.Environment["GIT_CONFIG_COUNT"] = "0";
        startInfo.Environment["GH_TOKEN"] = ResolveGhToken();
        startInfo.Environment["TERM"] = "xterm-256color";
        startInfo.Environment["COLUMNS"] = "120";
        startInfo.Environment["LINES"] = "40";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["SKILLVIEW_LOG"] = "debug";

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        WriteTerminalProbeResponses(process);
        string stderr = string.Empty;

        try
        {
            var cacheRoot = OperatingSystem.IsMacOS()
                ? Path.Combine(fixture["HOME"], "Library", "Caches") : fixture["XDG_CACHE_HOME"];
            var logDir = Path.Combine(cacheRoot, LogPaths.SubfolderName, LogPaths.LogsSubfolder);
            var ready = WaitFor(
                timeout: TimeSpan.FromSeconds(15),
                condition: () => HasStartupLog(logDir) && TranscriptShowsSearchView(transcriptPath),
                process: process);

            if (!ready)
            {
                // Reading a redirected stream to EOF while the TUI is still
                // alive blocks forever and prevents the finally cleanup from
                // running. Stop the owned process first so a readiness timeout
                // remains a bounded, diagnostic test failure.
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit();
                }
                stderr = process.StandardError.ReadToEnd();
            }

            Assert.True(ready, $"SkillView did not reach PTY startup readiness. stderr: {stderr}");

            // Some terminals send a bare Escape key. Follow it with Ctrl+Q
            // after the parser's normal escape-sequence timeout to verify the
            // documented quit path still works through the real PTY driver.
            process.StandardInput.Write("\u001b");
            process.StandardInput.Flush();
            Thread.Sleep(150);
            process.StandardInput.Write("\u0011");
            process.StandardInput.Flush();
            Assert.True(process.WaitForExit(5000), "SkillView did not quit after Escape then Ctrl+Q.");
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }

            try
            {
                root.Delete(recursive: true);
            }
            catch
            {
                // Best-effort cleanup for opt-in test sandboxes.
            }
        }
    }

    private static bool WaitFor(TimeSpan timeout, Func<bool> condition, Process process)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            if (process.HasExited)
            {
                return false;
            }

            WriteTerminalProbeResponses(process);
            Thread.Sleep(100);
        }

        return false;
    }

    private static void WriteTerminalProbeResponses(Process process)
    {
        if (process.HasExited)
        {
            return;
        }

        try
        {
            // /usr/bin/script supplies a PTY but no terminal emulator to answer
            // the driver's startup probes. Report the configured size, cursor
            // position, baseline device attributes, and no keyboard protocol.
            process.StandardInput.Write(
                "\u001b[8;40;120t\u001b[1;1R\u001b[?1;2c\u001b[?0u");
            process.StandardInput.Flush();
        }
        catch (InvalidOperationException)
        {
            // The process exited between the ownership check and the write.
        }
        catch (IOException)
        {
            // The PTY closed between the ownership check and the write.
        }
    }

    private static bool HasStartupLog(string logDir)
    {
        if (!Directory.Exists(logDir))
        {
            return false;
        }

        var latest = Directory.GetFiles(logDir, "skillview-*.log")
            .OrderByDescending(path => path, StringComparer.Ordinal)
            .FirstOrDefault();
        if (latest is null)
        {
            return false;
        }

        var text = File.ReadAllText(latest);
        return text.Contains("filesystem scan found", StringComparison.Ordinal)
            || text.Contains("scan roots resolved", StringComparison.Ordinal);
    }

    private static bool TranscriptShowsSearchView(string transcriptPath)
    {
        if (!File.Exists(transcriptPath))
        {
            return false;
        }

        var text = File.ReadAllText(transcriptPath);
        return text.Contains("SkillView", StringComparison.Ordinal)
            && (text.Contains("Search:", StringComparison.Ordinal)
                || text.Contains("Query:", StringComparison.Ordinal));
    }

    private static string ResolveBuiltBinaryPath()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        foreach (var rid in CandidateRids())
        {
            var path = Path.Combine(repoRoot, "src", "SkillView.App", "bin", "Debug", "net11.0", rid, "skillview");
            if (File.Exists(path))
            {
                return path;
            }
        }

        return Path.Combine(repoRoot, "src", "SkillView.App", "bin", "Debug", "net11.0", CandidateRids().First(), "skillview");
    }

    private static IEnumerable<string> CandidateRids()
    {
        if (OperatingSystem.IsMacOS())
        {
            yield return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
            yield return "osx-arm64";
            yield return "osx-x64";
            yield break;
        }

        if (OperatingSystem.IsLinux())
        {
            yield return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
            yield return "linux-x64";
            yield return "linux-arm64";
        }
    }

    private static string ResolveGhToken()
    {
        var token = System.Environment.GetEnvironmentVariable("GH_TOKEN");
        if (!string.IsNullOrWhiteSpace(token))
        {
            return token;
        }

        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "gh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
            },
        };
        process.StartInfo.ArgumentList.Add("auth");
        process.StartInfo.ArgumentList.Add("token");
        process.Start();
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0 && output.Length > 0, "PTY tests require GH_TOKEN or a working `gh auth token`.");
        return output;
    }
}
