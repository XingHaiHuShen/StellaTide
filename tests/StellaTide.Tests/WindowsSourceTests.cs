using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Settings;
using StellaTide.Views;
using StellaTide.Views.Controls;

namespace StellaTide.Tests;

public sealed class WindowsSourceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("StellaTide.Sources.");
    private string InRoot(string name) => Path.Combine(_root.FullName, name);
    private SourcePreferenceStore Store => new(_root.FullName);
    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void AppearanceImportAndLaterUpdatesDoNotAuthorizeAnUnfinishedSetup()
    {
        var old = _root.CreateSubdirectory("old");
        File.WriteAllText(Path.Combine(old.FullName, "theme.txt"), "dark");
        Assert.Equal((SourcePreferences.NewInstall, false), Store.LoadForStartup(false, old.FullName));
        Assert.Equal("dark", File.ReadAllText(InRoot("theme.txt")));
        Assert.Equal((SourcePreferences.NewInstall, false), Store.LoadForStartup(true, old.FullName));
        var skipped = SourcePreferences.NewInstall with { SetupComplete = true };
        Assert.True(Store.TrySave(skipped));
        Assert.Equal((skipped, false), Store.Load(true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PreviousInstallOnlyMigratesCodexOnce(bool handoff)
    {
        if (!handoff) File.WriteAllText(InRoot("session-activity.txt"), "off");
        Assert.Equal((SourcePreferences.Legacy, false), Store.Load(handoff));
        var only = SourcePreferences.Legacy.Enable(QuotaSource.Antigravity, true)
            .Enable(QuotaSource.Codex, false) with { AgyPath = InRoot("示例 tools/agy.exe") };
        Assert.True(Store.TrySave(only));
        Assert.Equal((only, false), Store.Load(true));
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("oversize")]
    [InlineData("directory")]
    [InlineData("locked")]
    public void InvalidAndUnreadablePreferencesDoNotEnableCodexOrOverwriteTheFile(string problem)
    {
        var path = InRoot("data-sources.json");
        File.WriteAllText(InRoot("theme.txt"), "light");
        if (problem == "directory") Directory.CreateDirectory(path);
        else File.WriteAllText(path, problem == "oversize" ? new string(' ', 65537) : "{");
        using var hold = problem == "locked" ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None) : null;
        Assert.Equal((SourcePreferences.NewInstall, true), Store.LoadForStartup(true, InRoot("missing")));
        Assert.False(File.Exists(InRoot(".legacy-preferences-imported")));
        if (problem == "directory") Assert.True(Directory.Exists(path));
        else Assert.Equal(problem == "oversize" ? 65537 : 1, new FileInfo(path).Length);
    }

    [Fact]
    public async Task NoCodexFactoryHookOrGrantAccessForNonCodexSources()
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int codex = 0, agy = 0, grants = 0;
        var ag = new AntigravityMonitor(path =>
        {
            agy++;
            return _ =>
            {
                signal.TrySetResult();
                return Task.FromResult(new AntigravityQuota([], []));
            };
        });
        await using var sources = new WindowsSources(Store.Load(false), Store.TrySave,
            () => { codex++; throw new InvalidOperationException(); }, () => { grants++; return true; },
            ag, _ => Assert.Fail());
        sources.Start();
        ag.Refresh();
        Assert.Equal(0, agy);
        Assert.True(sources.TryChange(sources.Preferences.Enable(QuotaSource.Antigravity, true)));
        await signal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sources.TryChange(sources.Preferences.Enable(QuotaSource.Antigravity, false)));
        ag.Refresh();
        Assert.Equal(new AntigravityReading(), ag.Current);
        Assert.Equal((0, 1, 0), (codex, agy, grants));
    }

    [Fact]
    public async Task WindowAndSourceAreSavedTogetherOrBothStayUnchangedAfterRestart()
    {
        var both = new SourcePreferences(true, true, QuotaSource.Antigravity);
        Assert.True(Store.TrySave(both));
        File.WriteAllText(InRoot("displayed-limit.txt"), "weekly");
        var next = both.PinCodex(DisplayedLimitPreference.MostConstrained);
        await using (var sources = Host())
        {
            Assert.Equal(DisplayedLimitPreference.Weekly, sources.Codex!.Usage.LimitSelection.Preferred);
            using (File.Open(InRoot("data-sources.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.False(sources.TryChange(next));
                Assert.True(sources.SettingsError);
                Assert.Equal(both, sources.Preferences);
                Assert.Equal(DisplayedLimitPreference.Weekly, sources.Codex.Usage.LimitSelection.Preferred);
                Assert.Empty(_root.GetFiles("*.tmp"));
            }
            Assert.Equal((both, false), Store.Load(false));
            Assert.True(sources.TryChange(next));
            Assert.False(sources.SettingsError);
            Assert.Equal(next, sources.Preferences);
        }
        await using var reopened = Host();
        Assert.Equal(next, reopened.Preferences);
        Assert.Equal(DisplayedLimitPreference.MostConstrained, reopened.Codex!.Usage.LimitSelection.Preferred);
    }

    [Fact]
    public async Task CleanExitRetriesARevocationThatWasBlockedDuringDisable()
    {
        int attempts = 0;
        Assert.True(Store.TrySave(SourcePreferences.Legacy));
        await using var owner = Host(revoke: () => ++attempts > 1);
        Assert.True(owner.TryChange(SourcePreferences.Legacy.Enable(QuotaSource.Codex, false)));
        await owner.CompleteChangeAsync();
        Assert.True(owner.SettingsError);
        await owner.DisposeAsync();
        Assert.True(owner.SaveForCleanExit());
        Assert.Equal(2, attempts);
        Assert.False(Store.Load(true).Preferences.CodexEnabled);
    }

    [Fact]
    public async Task AReenableWaitsForTheOldRunAndRequiresCleanGrants()
    {
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allow = false;
        Assert.True(Store.TrySave(SourcePreferences.Legacy));
        await using var owner = Host(drain.Task, () => allow);
        var first = owner.Codex;
        try
        {
            Assert.True(owner.TryChange(SourcePreferences.Legacy.Enable(QuotaSource.Codex, false)));
            Assert.True(owner.Busy);
            Assert.Null(owner.Codex);
            Assert.False(owner.TryChange(SourcePreferences.Legacy));
        }
        finally { drain.SetResult(); }
        await owner.CompleteChangeAsync();
        Assert.True(owner.SettingsError);
        Assert.False(owner.TryChange(SourcePreferences.Legacy));
        Assert.False(Store.Load(false).Preferences.CodexEnabled);
        allow = true;
        Assert.True(owner.TryChange(SourcePreferences.Legacy));
        Assert.NotNull(owner.Codex);
        Assert.NotSame(first, owner.Codex);
        Assert.False(owner.SettingsError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnsavedTimeFormatSurvivesRebuildingCodex(bool changeWhileEnabled)
    {
        var both = new SourcePreferences(true, true, QuotaSource.Codex);
        Assert.True(Store.TrySave(both));
        var path = InRoot("clock.txt");
        var store = new TimeFormatPreferenceStore(path);
        store.Save(TimeFormatPreference.TwentyFourHour);
        var timeFormat = new WindowsTimeFormat(store);
        var at = new DateTimeOffset(2030, 8, 31, 14, 5, 32, TimeSpan.Zero);
        var bucket = new UsageLimitBucket("codex", "Codex", true, [new("5h limit", 20, 300, null)], null, null, null, null);
        await using var owner = Host(timeFormat: timeFormat, reading: new(new([bucket], null, null), at));
        var first = owner.Codex!.Usage;
        await first.RefreshAsync();
        Assert.Contains(TimeTextFormatter.FormatTimeWithSeconds(at, TimeFormatPreference.TwentyFourHour), first.Current.UpdatedText);

        var expected = TimeTextFormatter.FormatTimeWithSeconds(at, TimeFormatPreference.TwelveHour);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (changeWhileEnabled)
            {
                timeFormat.Select(TimeFormatPreference.TwelveHour);
                first.Reformat();
                Assert.Contains(expected, first.Current.UpdatedText);
            }
            Assert.True(owner.TryChange(both.Enable(QuotaSource.Codex, false)));
            await owner.CompleteChangeAsync();
            Assert.Null(owner.Codex);
            if (!changeWhileEnabled) timeFormat.Select(TimeFormatPreference.TwelveHour);
        }

        Assert.True(owner.TryChange(both));
        var rebuilt = owner.Codex!.Usage;
        Assert.NotSame(first, rebuilt);
        await rebuilt.RefreshAsync();
        Assert.Contains(expected, rebuilt.Current.UpdatedText);
        Assert.Equal(TimeFormatPreference.TwelveHour, timeFormat.Current);
        Assert.Equal(TimeFormatPreference.TwentyFourHour, new WindowsTimeFormat(store).Current);
    }

    private WindowsSources Host(Task? drain = null, Func<bool>? revoke = null,
        WindowsTimeFormat? timeFormat = null, UsageSnapshot? reading = null)
    {
        timeFormat ??= new(new(InRoot("clock.txt")));
        WindowsCodexRun Create()
        {
            var source = new TestProvider(drain, reading);
            var monitor = new UsageMonitor(source);
            var reset = new RateLimitResetUseCase(source, monitor);
            var usage = new UsagePresenter(monitor, new(InRoot("displayed-limit.txt")), timeFormat,
                action => action(), _ => Assert.Fail());
            var activity = new WindowsSessionActivityPlugin(() => throw new InvalidOperationException());
            var plugins = new DetailedPluginCatalog(default, _ => { }, _ => Assert.Fail()) { SessionActivity = activity };
            return new(usage, plugins, activity, false, new(reset, () => timeFormat.Current), new(monitor, reset, null),
                _ => Assert.Fail());
        }
        return new(Store.Load(false), Store.TrySave, Create, revoke ?? (() => true),
            new(_ => throw new InvalidOperationException()), _ => Assert.Fail());
    }

    private sealed class TestProvider(Task? drain, UsageSnapshot? reading) : IUsageProvider, IRateLimitResetConsumer
    {
        public event EventHandler? RateLimitsChanged { add { } remove { } }
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }
        public Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(reading ?? throw new InvalidOperationException());
        public Task<RateLimitResetOutcome> ConsumeAsync(string? creditId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException();
        public ValueTask DisposeAsync() => new(drain ?? Task.CompletedTask);
    }
}
