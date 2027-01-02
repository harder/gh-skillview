using System.IO;
using SkillView.Gh;
using SkillView.Logging;
using SkillView.Subprocess;
using SkillView.Ui;
using Xunit;

namespace SkillView.Tests.Ui;

public sealed class InstallAgentCatalogTests : IDisposable
{
    private readonly string _homeDirectory;

    public InstallAgentCatalogTests()
    {
        _homeDirectory = Path.Combine(Path.GetTempPath(), "skillview-agent-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_homeDirectory);
    }

    [Theory]
    [InlineData("2.102.0", false)]
    [InlineData("2.106.1", true)]
    public async Task AutomaticStudioSelectionRequiresSupportedCliAndExplicitCustomInstallIsGuarded(string version, bool supportsStudio)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The isolated fake gh uses a POSIX shell.");
            return;
        }
        Directory.CreateDirectory(Path.Combine(_homeDirectory, ".studio"));
        Directory.CreateDirectory(Path.Combine(_homeDirectory, ".copilot"));
        var executable = Path.Combine(_homeDirectory, "gh");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(executable,
            $"#!/bin/sh\nif [ \"$1\" = --version ]; then echo 'gh version {version}'; else exit 91; fi\n", token);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var logger = new Logger();
        var runner = new ProcessRunner(logger, environment: new Dictionary<string, string> { ["HOME"] = _homeDirectory },
            defaultWorkingDirectory: _homeDirectory);

        var detected = await InstallAgentSelection.DetectAsync(runner, executable, logger, token);
        Assert.Contains("github-copilot", detected);
        Assert.Equal(supportsStudio, detected.Contains("wp-studio"));
        if (!supportsStudio)
        {
            var result = await new GhSkillInstallService(runner, logger).InstallAsync(executable, "owner/repo", "demo",
                new(Agents: ["wp-studio"], Path: Path.Combine(_homeDirectory, "custom")), token);
            Assert.False(result.Succeeded);
            Assert.Contains("requires GitHub CLI 2.106.1", result.ErrorMessage);
        }
    }

    [Fact]
    public void DetectInstalledAgents_PreservesNativeAmpAndClaudeOverrideWithoutInferringSharedConsumers()
    {
        Directory.CreateDirectory(Path.Combine(_homeDirectory, ".config", "amp"));
        Directory.CreateDirectory(Path.Combine(_homeDirectory, ".config", "agents"));
        var claude = Path.Combine(_homeDirectory, "claude-profile");
        Directory.CreateDirectory(claude);
        var found = InstallAgentCatalog.DetectInstalledGhIds(_homeDirectory, claudeConfigDir: claude);
        Assert.Contains("amp", found);
        Assert.Contains("claude-code", found);
        Assert.DoesNotContain("kimi-cli", found);
    }

    [Fact]
    public void DetectInstalledGhIds_UsesAgentHomeDirectories_NotSkillsDirectories()
    {
        Directory.CreateDirectory(Path.Combine(_homeDirectory, ".copilot"));

        var found = InstallAgentCatalog.DetectInstalledGhIds(_homeDirectory);

        Assert.Contains("github-copilot", found);
    }

    [Fact]
    public void DetectInstalledDisplayEntries_ReportAgentHomePath()
    {
        var antigravityHome = Path.Combine(_homeDirectory, ".gemini", "antigravity");
        Directory.CreateDirectory(antigravityHome);

        var found = InstallAgentCatalog.DetectInstalledDisplayEntries(_homeDirectory);

        Assert.Contains(found, entry => entry.Label == "Antigravity" && entry.Path == antigravityHome);
    }

    [Fact]
    public void DetectInstalledGhIds_UsesPiConfigurationOverride()
    {
        var piConfig = Path.Combine(_homeDirectory, "custom-pi-config");
        Directory.CreateDirectory(piConfig);

        var found = InstallAgentCatalog.DetectInstalledGhIds(_homeDirectory, piConfig);

        Assert.Contains("pi", found);
    }

    [Fact]
    public void DetectInstalledGhIds_UsesPiDefaultConfigurationDirectory()
    {
        Directory.CreateDirectory(Path.Combine(_homeDirectory, ".pi", "agent"));

        var found = InstallAgentCatalog.DetectInstalledGhIds(_homeDirectory);

        Assert.Contains("pi", found);
    }

    [Fact]
    public void DetectInstalledDisplayEntries_ReportsPiConfigurationOverride()
    {
        var piConfig = Path.Combine(_homeDirectory, "custom-pi-config");
        Directory.CreateDirectory(piConfig);

        var found = InstallAgentCatalog.DetectInstalledDisplayEntries(_homeDirectory, piConfig);

        Assert.Contains(found, entry => entry.Label == "Pi" && entry.Path == piConfig);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_homeDirectory, recursive: true);
        }
        catch
        {
        }
    }
}
