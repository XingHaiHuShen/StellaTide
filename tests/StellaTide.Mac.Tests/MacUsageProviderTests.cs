using System.Diagnostics;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Diagnostics;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Views;
using StellaTide.MacCheck;
using StellaTide.MacCheck.Tests;

namespace StellaTide.Mac.Tests;

public sealed class MacUsageProviderTests
{
    private const string Automatic = "/private/" + FakeCli.Marker + "/codex";
    private const string Selected = "/chosen path/bin/codex";

    private static CliLocation Locate(string? path) =>
        new(path is null ? CliSource.Path : CliSource.Override, path ?? Automatic, path is null, false);

    private static ProcessStartInfo Start(string argument, string scenario) => argument switch
    {
        "--version" => FakeCli.Launch("version"),
        "app-server" => FakeCli.Launch(scenario),
        _ => throw new InvalidOperationException("Unexpected launch argument.")
    };

    [Fact]
    public async Task OneReadProvidesBothTheSnapshotAndTheRedactedReport()
    {
        var launches = new List<string>();
        await using var provider = new MacUsageProvider(Locate, (file, argument) =>
        {
            Assert.Equal(Automatic, file);
            launches.Add(argument);
            return Start(argument, "both");
        });
        var before = DateTimeOffset.UtcNow;
        var snapshot = await provider.ReadUsageAsync();
        Assert.InRange(snapshot.FetchedAt, before, DateTimeOffset.UtcNow);
        Assert.Equal("plus", snapshot.RateLimits.PlanType);
        Assert.Collection(snapshot.GeneralWindows,
            five =>
            {
                Assert.Equal(300, five.WindowDurationMinutes);
                Assert.Equal(98, five.RemainingPercent);
                Assert.Null(five.ResetsAt);
            },
            weekly =>
            {
                Assert.Equal(10_080, weekly.WindowDurationMinutes);
                Assert.Equal(94, weekly.RemainingPercent);
                Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_893_456_000), weekly.ResetsAt);
            });
        var report = Assert.IsType<CheckReport>(provider.LastReport);
        Assert.Equal(typeof(MenuApplication).Assembly.GetName().Version!.ToString(3), report.ToolVersion.ToString());
        Assert.Equal(Locate(null), provider.LastLocation);
        Assert.True(report.FiveHours && report.Weekly && report.ResetTime);
        Assert.Equal(new Version(0, 123, 4), report.CliVersion);
        var json = report.ToJson();
        Assert.DoesNotContain("plus", json);
        Assert.DoesNotContain("1893456000", json);
        Assert.DoesNotContain(FakeCli.Marker, json);
        await provider.ReadUsageAsync();
        Assert.Equal(["--version", "app-server", "app-server"], launches);
    }

    [Fact]
    public async Task DetailsShareOneQuotaReadAndRemainOutsideTheReportAndPublicSnapshot()
    {
        var launches = new List<string>();
        var diagnostics = new List<string>();
        var scenario = "read-only-details";
        await using var provider = new MacUsageProvider(Locate, (_, argument) =>
        {
            launches.Add(argument);
            return Start(argument, scenario);
        });
        provider.DiagnosticMessage += (_, message) => diagnostics.Add(message);
        var snapshot = await provider.ReadUsageAsync();
        Assert.Equal(["--version", "app-server"], launches);
        var general = Assert.Single(snapshot.RateLimits.Limits);
        Assert.True(general.IsGeneral);
        Assert.Null(general.Credits);
        Assert.Null(general.IndividualLimit);
        Assert.Null(general.SpendControlReached);
        Assert.Null(general.ReachedState);
        Assert.Null(snapshot.RateLimits.ResetCredits);

        var resetSource = Assert.IsType<UsageRateLimits>(snapshot.ResetSource);
        Assert.Same(resetSource, snapshot.ResetLimits);
        Assert.Equal(snapshot.RateLimits.AccountKey, resetSource.AccountKey);
        Assert.Null(resetSource.PlanType);
        Assert.Null(Assert.Single(resetSource.Limits).IndividualLimit);
        Assert.Equal(2, resetSource.ResetCredits!.AvailableCount);
        var choice = Assert.Single(resetSource.ResetCredits.Credits!);
        Assert.Equal("card-" + FakeCli.Marker, choice.Id);
        Assert.True(choice.IsCodexRateLimitReset);
        Assert.Null(choice.Title);
        Assert.Null(choice.Description);

        var details = Assert.IsType<CreditDetails>(snapshot.ReadOnlyDetails);
        Assert.Equal("13579.24", details.Balance!.Balance);
        Assert.Equal("864.25", details.Spending!.Used);
        Assert.Equal(83, details.Spending.RemainingPercent);
        Assert.Equal(2, details.Resets!.Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(4070908800L), Assert.Single(details.Resets.Expirations));
        Assert.Equal(choice.ExpiresAt, Assert.Single(details.Resets.Expirations));
        Assert.Equal(["Preview 42", string.Empty], details.Models.Select(model => model.Name));
        Assert.DoesNotContain(FakeCli.Marker, JsonSerializer.Serialize(details), StringComparison.OrdinalIgnoreCase);
        var report = Assert.IsType<CheckReport>(provider.LastReport);
        Assert.True(report.FiveHours);
        Assert.False(report.Weekly);
        Assert.False(report.ResetTime);
        foreach (var text in new[] { report.ToJson(), JsonSerializer.Serialize(snapshot), snapshot.ToString() })
        {
            Assert.DoesNotContain(FakeCli.Marker, text);
            Assert.DoesNotContain("13579.24", text);
            Assert.DoesNotContain("864.25", text);
            Assert.DoesNotContain("Preview 42", text);
            Assert.DoesNotContain("4070908800", text);
            Assert.DoesNotContain(snapshot.RateLimits.AccountKey!, text);
        }

        scenario = "weekly";
        var next = await provider.ReadUsageAsync();
        Assert.Null(next.ReadOnlyDetails);
        Assert.Null(next.ResetLimits.ResetCredits);
        Assert.Null(next.ResetLimits.AccountKey);
        Assert.Equal(["--version", "app-server", "app-server"], launches);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task KeepsGeneralWindowsAndDropsCardDetailsAndRawIdentifiers()
    {
        await using var provider = new MacUsageProvider(Locate, (_, argument) => Start(argument, "noise"));
        var diagnostics = new List<string>();
        provider.DiagnosticMessage += (_, message) => diagnostics.Add(message);
        var snapshot = await provider.ReadUsageAsync();
        Assert.Equal(37.571, Assert.Single(snapshot.GeneralWindows).UsedPercent);
        Assert.Null(snapshot.RateLimits.ResetCredits);
        // A supplied card lacking its type and expiry is display-only.
        Assert.Equal(8, snapshot.ResetLimits.ResetCredits!.AvailableCount);
        Assert.Empty(snapshot.ResetLimits.ResetCredits.Credits!);
        Assert.Null(Assert.Single(snapshot.RateLimits.Limits).Credits);
        Assert.DoesNotContain(FakeCli.Marker, snapshot.RateLimits.AccountKey);
        var json = provider.LastReport!.ToJson();
        Assert.DoesNotContain(FakeCli.Marker, json);
        Assert.DoesNotContain("37.571", json);
        Assert.DoesNotContain(snapshot.RateLimits.AccountKey!, json);
        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("broken-model")]
    public async Task PartialQuotaKeepsTheValidWindowAndHistoryButTheReportStillFlagsTheReply(string scenario)
    {
        await using var provider = new MacUsageProvider(Locate, (_, argument) =>
            scenario == "history" ? FakeCli.Launch("--token-cli", "normal") : Start(argument, scenario));
        var snapshot = await provider.ReadUsageAsync();
        Assert.Equal(98, Assert.Single(snapshot.GeneralWindows).RemainingPercent);
        var report = Assert.IsType<CheckReport>(provider.LastReport);
        Assert.Equal(CheckResult.InvalidReply, report.Result);
        Assert.False(report.FiveHours || report.Weekly || report.Other || report.ResetTime);
        Assert.DoesNotContain("usedPercent", report.ToJson());
        var reading = new Reading().Success(snapshot, report);
        var panel = QuotaPanel.From(reading, MenuMode.FiveHours);
        Assert.Equal("98%", panel.Title);
        Assert.Equal(MenuMode.Weekly, panel.Selected);
        Assert.Equal(Strings.GetForCulture("Warning_PartialQuota", System.Globalization.CultureInfo.CurrentUICulture), panel.Warning);
        Assert.Contains(panel.Warning, panel.Tooltip);
        scenario = "history";
        await using (var history = provider.CreateAccountTokenSource())
            Assert.NotNull(await history.ReadAsync());
        scenario = "weekly";
        var next = await provider.ReadUsageAsync();
        Assert.Equal(CheckResult.Ready, provider.LastReport!.Result);
        var recovered = QuotaPanel.From(reading.Success(next, provider.LastReport), MenuMode.FiveHours);
        Assert.Equal("100%", recovered.Title);
        Assert.Empty(recovered.Warning);
    }

    [Theory]
    [InlineData("model", "Quota.NoGeneralQuota")]
    [InlineData("no-windows", "Quota.NoGeneralQuota")]
    [InlineData("unknown-window", "Quota.InvalidReply")]
    [InlineData("bad-init", "Initialize.InvalidReply")]
    [InlineData("unauthorized", "Quota.SignIn")]
    [InlineData("network", "Quota.Network")]
    [InlineData("unknown", "Quota.Rejected")]
    public async Task ExposesOnlyTheFailureCategory(string scenario, string expected)
    {
        await using var provider = new MacUsageProvider(Locate, (_, argument) => Start(argument, scenario));
        var diagnostics = new List<string>();
        provider.DiagnosticMessage += (_, message) => diagnostics.Add(message);
        var error = await Record.ExceptionAsync(() => provider.ReadUsageAsync());
        Assert.NotNull(error);
        Assert.Equal(expected, error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(expected, Assert.Single(diagnostics));
        var report = Assert.IsType<CheckReport>(provider.LastReport);
        Assert.Equal(expected, $"{report.Stage}.{report.Result}");
        Assert.DoesNotContain(FakeCli.Marker, report.ToJson());
    }

    [Fact]
    public async Task InvalidManualChoiceNeverLaunchesAnAutomaticFallback()
    {
        await using var provider = new MacUsageProvider(
            path => new(path is null ? CliSource.Missing : CliSource.Override, null, false, false),
            (_, _) => throw new InvalidOperationException(FakeCli.Marker));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ReadUsageAsync());
        Assert.Equal(CheckResult.Missing, provider.LastReport!.Result);
        provider.SelectExecutable(Selected);
        Assert.Null(provider.LastLocation);
        Assert.Null(provider.LastReport);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ReadUsageAsync());
        Assert.Equal("Locate.InvalidOverride", error.Message);
        Assert.Equal(CheckResult.InvalidOverride, provider.LastReport!.Result);
        Assert.DoesNotContain(Selected, provider.LastReport.ToJson());
    }

    [Fact]
    public async Task DiscoveryFailureKeepsThePrivatePathOutOfTheError()
    {
        await using var provider = new MacUsageProvider(
            _ => throw new UnauthorizedAccessException(Automatic),
            (_, _) => throw new InvalidOperationException(FakeCli.Marker));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ReadUsageAsync());
        Assert.Equal("Locate.Missing", error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(FakeCli.Marker, provider.LastReport!.ToJson());
    }

    [Fact]
    public async Task LaunchErrorsDoNotExposePrivatePathsOrReuseAValidReport()
    {
        bool fail = false;
        await using var provider = new MacUsageProvider(Locate, (path, argument) =>
            fail ? throw new IOException(path) : Start(argument, "weekly"));
        await provider.ReadUsageAsync();
        Assert.Equal(CheckResult.Ready, provider.LastReport!.Result);
        fail = true;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ReadUsageAsync());
        Assert.Equal("Start.LaunchFailed", error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(CheckResult.LaunchFailed, provider.LastReport!.Result);
        Assert.DoesNotContain(FakeCli.Marker, provider.LastReport.ToJson());
    }

    [Fact]
    public async Task ALauncherWithNoRecognizableVersionIsProbedOnlyOncePerPath()
    {
        var current = Automatic;
        var versions = new List<string>();
        await using var provider = new MacUsageProvider(_ => Locate(current), (file, argument) =>
        {
            if (argument != "--version") return Start(argument, "weekly");
            versions.Add(file);
            return FakeCli.Launch(file == Automatic ? "version-private" : "version");
        });
        await provider.ReadUsageAsync();
        await provider.ReadUsageAsync();
        Assert.Null(provider.LastReport!.CliVersion);
        Assert.DoesNotContain(FakeCli.Marker, provider.LastReport.ToJson());
        current = Selected;
        await provider.ReadUsageAsync();
        Assert.Equal(new Version(0, 123, 4), provider.LastReport!.CliVersion);
        Assert.Equal([Automatic, Selected], versions);
    }

    [Fact]
    public async Task RediscoveredCliInvalidatesTheOldAccountBeforeStartingTheNextProbe()
    {
        string current = Automatic;
        string scenario = "read-only-details";
        var reading = new Reading();
        var launches = new List<string>();
        await using var provider = new MacUsageProvider(_ => Locate(current), (file, argument) =>
        {
            if (argument == "app-server") launches.Add(file);
            return Start(argument, scenario);
        });
        provider.RateLimitsChanged += (_, args) =>
        {
            Assert.IsType<UsageAccountChangedEventArgs>(args);
            Assert.Null(provider.LastReport);
            reading = new();
        };
        reading = reading.Success(await provider.ReadUsageAsync(), provider.LastReport);
        var oldScope = reading.AccountScope;
        Assert.NotNull(reading.Snapshot!.ReadOnlyDetails);
        current = Selected;
        var replacement = await provider.ReadUsageAsync();
        Assert.Null(reading.Snapshot);
        reading = reading.Success(replacement, provider.LastReport);
        Assert.NotSame(oldScope, reading.AccountScope);
        current = Automatic;
        scenario = "network";
        await Assert.ThrowsAsync<IOException>(() => provider.ReadUsageAsync());
        Assert.Null(reading.Failure(provider.LastReport).Snapshot);
        Assert.Equal([Automatic, Selected, Automatic], launches);
    }

    [Fact]
    public async Task RediscoveryUnderTheMonitorProbesTheReplacementOnlyOnce()
    {
        string current = Automatic;
        var launches = new List<string>();
        var provider = new MacUsageProvider(_ => Locate(current), (file, argument) =>
        {
            if (argument == "app-server") launches.Add(file);
            return Start(argument, "read-only-details");
        });
        await using var monitor = new UsageMonitor(provider);
        await monitor.StartAsync();
        var key = monitor.AccountKey;
        var generation = monitor.AccountGeneration;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.SnapshotUpdated += _ => completed.TrySetResult();
        current = Selected;
        await monitor.RefreshAsync();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(key, monitor.AccountKey);
        Assert.NotSame(generation, monitor.AccountGeneration);
        Assert.Equal([Automatic, Selected], launches);
    }

    [Fact]
    public async Task SelectingAnotherExecutableInvalidatesTheVersionAndCanReturnToAutomatic()
    {
        var versions = new List<string>();
        await using var provider = new MacUsageProvider(Locate, (file, argument) =>
        {
            if (argument == "--version") versions.Add(file);
            return Start(argument, file == Selected ? "weekly" : "other");
        });
        int changes = 0;
        provider.RateLimitsChanged += (_, args) =>
        {
            Assert.IsType<UsageAccountChangedEventArgs>(args);
            Assert.Null(provider.LastLocation);
            Assert.Null(provider.LastReport);
            changes++;
        };

        await provider.ReadUsageAsync();
        provider.SelectExecutable(Selected);
        var weekly = Assert.Single((await provider.ReadUsageAsync()).GeneralWindows);
        Assert.Equal(10_080, weekly.WindowDurationMinutes);
        Assert.Equal(100, weekly.RemainingPercent);
        Assert.True(provider.LastReport!.Weekly);
        Assert.False(provider.LastReport.FiveHours);
        provider.SelectExecutable(Selected);
        Assert.Equal(Selected, provider.LastLocation!.Executable);
        provider.SelectExecutable(null);
        await provider.ReadUsageAsync();
        Assert.True(provider.LastReport!.Other);
        Assert.Equal(Automatic, provider.LastLocation!.Executable);
        Assert.Equal(2, changes);
        Assert.Equal([Automatic, Selected, Automatic], versions);
    }

    [Fact]
    public async Task SelectionCancelsAPendingReadAndOnlyTheReplacementReachesTheMonitor()
    {
        var starting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new MacUsageProvider(Locate, (file, argument) =>
        {
            if (argument == "app-server" && file == Automatic) starting.TrySetResult();
            return Start(argument, file == Automatic ? "read-timeout" : "weekly");
        });
        await using var monitor = new UsageMonitor(provider);
        var updated = new TaskCompletionSource<UsageSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = new List<UsageRefreshError>();
        monitor.RefreshFailed += failures.Add;
        monitor.SnapshotUpdated += snapshot => updated.TrySetResult(snapshot);
        var stale = monitor.StartAsync();
        await starting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        provider.SelectExecutable(Selected);
        await stale.WaitAsync(TimeSpan.FromSeconds(5));
        var snapshot = await updated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(10_080, Assert.Single(snapshot.GeneralWindows).WindowDurationMinutes);
        Assert.Equal(Selected, provider.LastLocation!.Executable);
        Assert.True(provider.LastReport!.Weekly);
        Assert.Empty(failures);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationOrDisposalEndsPendingReadsWithoutPublishingAReport(bool dispose)
    {
        var starting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = new MacUsageProvider(Locate, (_, argument) =>
        {
            if (argument == "app-server") starting.TrySetResult();
            return Start(argument, "init-timeout");
        });
        using var cancel = new CancellationTokenSource();
        var read = provider.ReadUsageAsync(cancel.Token);
        await starting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (dispose) await provider.DisposeAsync();
        else await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(provider.LastReport);
        Assert.Null(provider.LastLocation);
    }
}
