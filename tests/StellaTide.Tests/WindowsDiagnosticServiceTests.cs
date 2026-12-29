using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StellaTide.Diagnostics;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Codex.Hooks;

namespace StellaTide.Tests;

public sealed class WindowsDiagnosticServiceTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private static readonly string[] Events = ["userPromptSubmit", "stop", "sessionEnd", "interrupt", "permissionRequest"];
    private const string Weekly = """
        {"id":2,"result":{"accountId":"private-account","rateLimits":{"planType":"private-plan","primary":{"usedPercent":53.75,"windowDurationMins":10080,"resetsAt":1800000012}}}}
        """;
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("StellaTide private-diagnostic ");
    private string FilePath(string name) => Path.Combine(_directory.FullName, name);
    private string Command => FilePath("codex.cmd");
    private string Hooks => FilePath("hooks.json");
    private string Config => FilePath("config.toml");
    private string Calls => FilePath("calls.txt");
    private CodexHookConfigurationManager Manager => new(Hooks, Config);
    private WindowsDiagnosticService Service(TimeSpan? timeout = null) =>
        new(() => Command, Manager.PlanInstall, customCli: true, timeout);

    public void Dispose() => _directory.Delete(recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDoesNotWaitForABlockedFileLookupOrLaunchAfterItReturns(bool connect)
    {
        InstallFakeCli();
        using var cancellation = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string Locate()
        {
            started.SetResult();
            release.Wait(TimeSpan.FromSeconds(15));
            finished.SetResult();
            return Command;
        }
        var service = new WindowsDiagnosticService(Locate, Manager.PlanInstall, customCli: true);
        var check = connect ? service.CheckConnectionAsync(cancellation.Token) : service.CheckLocalAsync(cancellation.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            release.Set();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.False(File.Exists(Calls));
    }

    [Fact]
    public async Task ExtraLaunchersAndLockedSettingsAreReportedWithoutOpeningAnyCliOrExportingPaths()
    {
        InstallFakeCli();
        var repeated = $"\"{_directory.FullName}\";{_directory.FullName}\\.;{_directory.FullName.ToUpperInvariant()}";
        bool Other(string path) => CodexExecutableLocator.HasOtherCommand(path, Command, repeated);
        Assert.False(Other(Command));
        File.WriteAllText(FilePath("codex.exe"), "unused");
        Assert.True(Other(Command));
        var file = FilePath("private-display.txt");
        DisplayPreferenceFiles Preferences() => WindowsDiagnosticService.InspectPreferences([file, FilePath("absent.txt")]);
        var service = new WindowsDiagnosticService(() => Command, Manager.PlanInstall, customCli: true,
            otherCommand: Other, preferences: Preferences);
        var empty = await service.CheckLocalAsync(CancellationToken.None);
        Assert.True(empty.MultipleCli);
        Assert.Equal(DisplayPreferenceFiles.NoFiles, empty.DisplayPreferences);
        File.WriteAllText(file, "private-preference");
        var readable = await service.CheckLocalAsync(CancellationToken.None);
        Assert.Equal(DisplayPreferenceFiles.Readable, readable.DisplayPreferences);
        Assert.DoesNotContain("private-", readable.ToJson(), StringComparison.Ordinal);
        using var locked = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var blocked = await service.CheckLocalAsync(CancellationToken.None);
        Assert.Equal(DisplayPreferenceFiles.Unavailable, blocked.DisplayPreferences);
        Assert.Equal("Preferences.Unavailable", blocked.ErrorCode);
        Assert.DoesNotContain("private-", blocked.ToJson(), StringComparison.Ordinal);
        Assert.False(File.Exists(Calls));
    }

    [Fact]
    public async Task LocalInspectionNeverStartsTheCliOrWritesConfiguration()
    {
        InstallFakeCli();
        var service = Service();
        var local = await service.CheckLocalAsync(CancellationToken.None);
        Assert.True(local.CanConnect);
        Assert.True(local.CustomCli);
        Assert.Equal(WindowsCliSource.Override, local.CliSource);
        Assert.Null(local.CliVersion);
        Assert.Null(local.Initialize);
        Assert.Null(local.Quota);
        Assert.Null(local.HookQuery);
        Assert.Equal(HookConfiguration.Missing, local.Hooks);
        Assert.Equal(HookTrust.NotChecked, local.HookTrust);
        Assert.Null(local.ErrorCode);
        Assert.False(File.Exists(Hooks));
        Assert.False(File.Exists(Config));

        const string malformed = """{"hooks":"private-invalid"}""";
        File.WriteAllText(Hooks, malformed);
        var broken = await service.CheckLocalAsync(CancellationToken.None);
        Assert.Equal(HookConfiguration.Unavailable, broken.Hooks);
        Assert.DoesNotContain("private-", broken.ToJson(), StringComparison.Ordinal);
        Assert.Equal(malformed, File.ReadAllText(Hooks));

        const string disabled = "[features]\nhooks = false\n";
        File.WriteAllText(Config, disabled);
        var blocked = await service.CheckLocalAsync(CancellationToken.None);
        Assert.Equal(HookConfiguration.Disabled, blocked.Hooks);
        using (File.Open(Config, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var locked = await service.CheckLocalAsync(CancellationToken.None);
            Assert.Equal(HookConfiguration.Unavailable, locked.Hooks);
            var plan = Manager.PlanInstall();
            Assert.Equal(CodexHookConfigurationErrorKind.InvalidConfiguration, plan.ErrorKind);
            Assert.Throws<InvalidOperationException>(() => Manager.Apply(plan));
        }
        Assert.Equal(disabled, File.ReadAllText(Config));
        Assert.Equal(malformed, File.ReadAllText(Hooks));
        Assert.False(File.Exists(Calls));
    }

    [Theory]
    [InlineData(false, "Locate.Missing")]
    [InlineData(true, "Locate.InvalidOverride")]
    public async Task MissingCliStopsBeforeConnectionAndDoesNotExposeThePath(bool custom, string code)
    {
        var service = new WindowsDiagnosticService(
            () => throw new FileNotFoundException("private-path", Command), Manager.PlanInstall, custom);
        var report = await service.CheckConnectionAsync(CancellationToken.None);
        Assert.False(report.CanConnect);
        Assert.Equal(code, report.ErrorCode);
        Assert.Null(report.Initialize);
        Assert.DoesNotContain("private-", report.ToJson(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("trusted", "Trusted", null)]
    [InlineData("untrusted", "Pending", "Hooks.Pending")]
    [InlineData("modified", "Modified", "Hooks.Modified")]
    public async Task ExplicitConnectionReadsQuotaAndTrustOnceAndExportsOnlyThePreview(
        string permissionStatus, string expected, string? code)
    {
        InstallFakeCli();
        ConfigureHooks(permissionStatus);
        var before = File.ReadAllBytes(Hooks);
        var report = await Service().CheckConnectionAsync(CancellationToken.None);
        output.WriteLine($"Initialize: {report.Initialize} {report.InitializeMs} ms, " +
            $"quota: {report.Quota} {report.QuotaMs} ms, hooks: {report.HookQuery} {report.HooksMs} ms");
        Assert.Equal(new Version(1, 2, 3), report.CliVersion);
        Assert.Equal(CheckResult.Ready, report.Initialize);
        Assert.Equal(CheckResult.Ready, report.Quota);
        Assert.True(report.Weekly && report.ResetTime);
        Assert.False(report.FiveHours || report.Other);
        Assert.Equal(CheckResult.Ready, report.HookQuery);
        Assert.Equal(expected, report.HookTrust.ToString());
        Assert.Equal("NotTested", report.HookDelivery);
        Assert.Equal(code, report.ErrorCode);
        Assert.Equal(["--version", "app-server", "initialize", "initialized", "account/rateLimits/read", "hooks/list"],
            File.ReadAllLines(Calls));
        Assert.Equal(before, File.ReadAllBytes(Hooks));

        var preview = report.ToJson();
        var path = FilePath("report.json");
        report.Save(path);
        Assert.Throws<IOException>(() => report.Save(path));
        Assert.Equal(Encoding.UTF8.GetBytes(preview), File.ReadAllBytes(path));
        Assert.DoesNotContain("private-", preview, StringComparison.Ordinal);
        Assert.DoesNotContain("53.75", preview, StringComparison.Ordinal);
        Assert.DoesNotContain("1800000012", preview, StringComparison.Ordinal);
        Assert.DoesNotContain("canConnect", preview, StringComparison.Ordinal);
        var json = JsonElement.Parse(preview);
        Assert.Equal("StellaTide.Check/1", json.GetProperty("format").GetString());
        Assert.Equal(typeof(WindowsDiagnosticService).Assembly.GetName().Version!.ToString(3),
            json.GetProperty("appVersion").GetString());
        Assert.Throws<InvalidDataException>(() => (report with { HooksMs = -1 }).ToJson());
        Assert.Throws<InvalidDataException>(() => (report with { Weekly = false }).ToJson());
        Assert.Throws<InvalidDataException>(() => (report with { CliSource = (WindowsCliSource)999 }).Save(FilePath("bad.json")));
        Assert.False(File.Exists(FilePath("bad.json")));
    }

    [Fact]
    public async Task PartialHookConfigurationIsReportedWithoutQueryingTrustOrChangingFiles()
    {
        InstallFakeCli();
        var partial = JsonNode.Parse(Manager.PlanInstall().ProposedContent)!;
        Assert.True(partial["hooks"]!.AsObject().Remove("PermissionRequest"));
        var original = partial.ToJsonString();
        File.WriteAllText(Hooks, original);
        var report = await Service().CheckConnectionAsync(CancellationToken.None);
        Assert.Equal(CheckResult.Ready, report.Quota);
        Assert.Equal(HookConfiguration.UpdateRequired, report.Hooks);
        Assert.Equal("Hooks.UpdateRequired", report.ErrorCode);
        Assert.Null(report.HookQuery);
        Assert.Equal(HookTrust.NotChecked, report.HookTrust);
        Assert.Equal(["--version", "app-server", "initialize", "initialized", "account/rateLimits/read"],
            File.ReadAllLines(Calls));
        Assert.Equal(original, File.ReadAllText(Hooks));
        Assert.DoesNotContain("private-", report.ToJson(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthenticationAndUnsupportedTrustErrorsRemainIndependentAndPrivate()
    {
        InstallFakeCli();
        ConfigureHooks("trusted");
        File.WriteAllText(FilePath("2.json"), """{"id":2,"error":{"code":401,"message":"private-auth"}}""");
        File.WriteAllText(FilePath("3.json"), """{"id":3,"error":{"code":-32601,"message":"private-hooks"}}""");
        var report = await Service().CheckConnectionAsync(CancellationToken.None);
        Assert.Equal(CheckResult.SignIn, report.Quota);
        Assert.Equal("Quota.SignIn", report.ErrorCode);
        Assert.Equal(CheckResult.Unsupported, report.HookQuery);
        Assert.Equal(HookTrust.Unavailable, report.HookTrust);
        Assert.DoesNotContain("private-", report.ToJson(), StringComparison.Ordinal);
        Assert.Equal(6, File.ReadAllLines(Calls).Length);
    }

    [Fact]
    public async Task UsableWeeklyQuotaDoesNotHideAMalformedSiblingInTheReport()
    {
        InstallFakeCli();
        File.WriteAllText(FilePath("2.json"), """
            {"id":2,"result":{"rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":"37"},"secondary":{"usedPercent":2,"windowDurationMins":10080}}}}}
            """);
        var report = await Service().CheckConnectionAsync(CancellationToken.None);
        Assert.Equal("Quota.InvalidReply", report.ErrorCode);
        Assert.False(report.Weekly);
        Assert.DoesNotContain("usedPercent", report.ToJson());
    }

    [Fact]
    public async Task InvalidHandshakeStopsBeforeAccountAndTrustQueries()
    {
        InstallFakeCli();
        File.WriteAllText(FilePath("1.json"), """{"id":1,"result":"private-invalid"}""");
        var report = await Service().CheckConnectionAsync(CancellationToken.None);
        Assert.Equal("Initialize.InvalidReply", report.ErrorCode);
        Assert.Null(report.Quota);
        Assert.Null(report.HookQuery);
        Assert.Equal(["--version", "app-server", "initialize"], File.ReadAllLines(Calls));
        Assert.DoesNotContain("private-", report.ToJson(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HungInitializationTimesOutButCallerCancellationPropagates()
    {
        File.WriteAllText(Command, """
            @echo off
            if "%~1"=="--version" exit /b 0
            set /p request=
            set /p wait=
            """, Encoding.ASCII);
        var report = await Service(TimeSpan.FromMilliseconds(500)).CheckConnectionAsync(CancellationToken.None);
        Assert.Equal("Initialize.TimedOut", report.ErrorCode);
        Assert.Null(report.Quota);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service().CheckConnectionAsync(cancel.Token));
    }

    private void ConfigureHooks(string permissionStatus)
    {
        var manager = Manager;
        manager.Apply(manager.PlanInstall());
        var hooks = Events.Select(eventName => new
        {
            eventName,
            command = eventName == "permissionRequest" ? CodexActivityHookBridge.PermissionCommand : CodexActivityHookBridge.Command,
            enabled = true,
            trustStatus = eventName == "permissionRequest" ? permissionStatus : "trusted"
        });
        var reply = new { id = 3, result = new { data = new[] { new { cwd = "private-cwd", hooks } } } };
        File.WriteAllText(FilePath("3.json"), JsonSerializer.Serialize(reply));
    }

    private void InstallFakeCli()
    {
        File.WriteAllText(FilePath("1.json"), """{"id":1,"result":{"userAgent":"private-user"}}""");
        File.WriteAllText(FilePath("2.json"), Weekly);
        // Keep the launcher ASCII even when the checkout path is not.
        var assembly = typeof(DiagnosticCli).Assembly.Location;
        File.Copy(assembly, FilePath("fixture.dll"));
        File.Copy(Path.ChangeExtension(assembly, ".runtimeconfig.json"), FilePath("fixture.runtimeconfig.json"));
        File.WriteAllText(Command, """
            @echo off
            >>"%~dp0calls.txt" echo %~1
            if "%~1"=="--version" (
              echo codex-cli 1.2.3
              exit /b 0
            )
            echo private-stdout
            >&2 echo private-stderr
            if not defined DOTNET_HOST_PATH set "DOTNET_HOST_PATH=dotnet"
            "%DOTNET_HOST_PATH%" "%~dp0fixture.dll" --diagnostic-cli
            """, Encoding.ASCII);
    }
}
