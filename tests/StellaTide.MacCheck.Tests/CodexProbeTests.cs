using StellaTide.Diagnostics;

namespace StellaTide.MacCheck.Tests;

public sealed class CodexProbeTests
{
    internal static readonly CheckReport Initial = new(CheckReport.CurrentFormat, Program.VersionNumber,
        new Version(15, 6), CliSource.Homebrew, false, false, false, false);

    [Fact]
    public void UsesExactLauncherArgumentAndOnlyExtendsChildPath()
    {
        string executable = Path.Combine(Path.GetTempPath(), "custom location", "codex");
        string? original = Environment.GetEnvironmentVariable("PATH");
        var start = CodexProbe.StartInfo(executable, "app-server");
        Assert.Equal(executable, start.FileName);
        Assert.Equal("app-server", Assert.Single(start.ArgumentList));
        Assert.False(start.UseShellExecute);
        Assert.True(start.RedirectStandardError && start.RedirectStandardInput && start.RedirectStandardOutput);
        Assert.Empty(start.StandardInputEncoding!.GetPreamble());
        Assert.Equal(Path.GetDirectoryName(executable), start.Environment["PATH"]!.Split(Path.PathSeparator)[0]);
        Assert.Equal(original, Environment.GetEnvironmentVariable("PATH"));
    }

    [Theory]
    [InlineData("/usr/bin:/bin", "/custom/bin:/usr/bin:/bin:/opt/homebrew/bin")]
    [InlineData("/opt/homebrew/bin:/bin", "/custom/bin:/opt/homebrew/bin:/bin")]
    [InlineData(null, "/custom/bin:/opt/homebrew/bin")]
    public void FinderCanStartNpmWithNodeOutsideTheLauncherDirectory(string? inherited, string expected)
    {
        var path = CodexProbe.LauncherPath("/custom/bin", inherited, file => file == "/opt/homebrew/bin/node", ':');
        Assert.Equal(expected, path);
        Assert.Equal("/custom/bin:/bin", CodexProbe.LauncherPath("/custom/bin", "/bin", _ => false, ':'));
    }

    [Theory]
    [InlineData("version", "0.123.4")]
    [InlineData("version-flood", null)]
    [InlineData("version-private", null)]
    public async Task RecordsOnlyRecognizedNumericVersions(string scenario, string? expected)
    {
        var version = await CodexCheck.ReadVersionAsync(FakeCli.Launch(scenario));
        Assert.Equal(expected, version?.ToString());
    }

    [Theory]
    [InlineData("weekly", false, true, false, false)]
    [InlineData("both", true, true, false, true)]
    [InlineData("other", false, false, true, false)]
    [InlineData("noise", true, false, false, false)]
    public async Task ReportsOnlyWindowCapabilities(string scenario, bool five, bool week, bool other, bool reset)
    {
        var result = await CodexProbe.QueryAsync(Initial, FakeCli.Launch(scenario));
        Assert.Equal(CheckResult.Ready, result.Result);
        Assert.Equal((five, week, other, reset), (result.FiveHours, result.Weekly, result.Other, result.ResetTime));
        string json = result.ToJson();
        Assert.DoesNotContain(FakeCli.Marker, json);
        Assert.DoesNotContain("37.571", json);
        Assert.DoesNotContain("1893456000", json);
        Assert.DoesNotContain("account", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("credit", json, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("model", "Quota.NoGeneralQuota")]
    [InlineData("no-windows", "Quota.NoGeneralQuota")]
    [InlineData("unknown-window", "Quota.InvalidReply")]
    [InlineData("partial", "Quota.InvalidReply")]
    [InlineData("bad-reply", "Quota.InvalidReply")]
    [InlineData("empty", "Quota.InvalidReply")]
    [InlineData("unauthorized", "Quota.SignIn")]
    [InlineData("authentication", "Quota.SignIn")]
    [InlineData("network", "Quota.Network")]
    [InlineData("port-number", "Quota.Network")]
    [InlineData("request-id", "Quota.Network")]
    [InlineData("negative-number", "Quota.Rejected")]
    [InlineData("unavailable", "Quota.Unsupported")]
    [InlineData("throttle", "Quota.Throttled")]
    [InlineData("unknown", "Quota.Rejected")]
    [InlineData("close", "Initialize.Disconnected")]
    [InlineData("bad-init", "Initialize.InvalidReply")]
    [InlineData("init-timeout", "Initialize.TimedOut")]
    [InlineData("read-timeout", "Quota.TimedOut")]
    public async Task DistinguishesFailureStagesWithoutEchoingErrors(string scenario, string expected)
    {
        // Cold .NET launches on a busy Windows runner can exceed two seconds.
        // Only shorten deadlines for the two deliberately stalled responses.
        TimeSpan? timeout = scenario switch
        {
            "init-timeout" => TimeSpan.FromSeconds(2),
            "read-timeout" => TimeSpan.FromSeconds(8),
            _ => null
        };
        var result = await CodexProbe.QueryAsync(Initial, FakeCli.Launch(scenario), timeout)
            .WaitAsync(TimeSpan.FromSeconds(40));
        Assert.Equal(expected, $"{result.Stage}.{result.Result}");
        Assert.DoesNotContain(FakeCli.Marker, result.ToJson());
    }

    [Fact]
    public async Task InvalidExecutablePathNeverEntersTheReport()
    {
        var start = CodexProbe.StartInfo(Path.Combine(Path.GetTempPath(), FakeCli.Marker, "missing"), "app-server");
        var result = await CodexProbe.QueryAsync(Initial, start);
        Assert.Equal(CheckStage.Start, result.Stage);
        Assert.Equal(CheckResult.LaunchFailed, result.Result);
        Assert.DoesNotContain(FakeCli.Marker, result.ToJson());
    }
}
