using System.Globalization;
using System.Threading.Channels;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Diagnostics;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Mac.Views;
using StellaTide.MacCheck;
using StellaTide.Views.ViewModels;
using static StellaTide.Mac.Tests.PanelLayoutChecks;

namespace StellaTide.Mac.Tests;

public sealed class TokenPanelTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 3, 1, 0, 0, TimeSpan.FromHours(8));
    private static readonly DateOnly Today = new(2027, 1, 3);
    private static readonly QuotaRow Weekly = new("Weekly", 80, "Reset", new(20, 30));
    private static readonly QuotaPanel Quota = new("80%", "", "", "Updated", "", [Weekly],
        MenuMode.Weekly, [MenuMode.Weekly, MenuMode.Icon]);

    private static UsageSnapshot Snapshot(string? key = "a") =>
        new(new UsageRateLimits([], null, null) { AccountKey = key }, Now);

    private static TokenActivitySummary Usage(long tokens) =>
        new(tokens, null, null, null, null, [new(Today, tokens)]);

    private static UsageAnalysisSnapshot Analysis(long cached) =>
        new(QuotaSource.Codex, UsageAnalysisScope.Local, Today,
            [new(Today, TokenSourceProfile.Codex.Analyze(new(110, 100, cached, 0, 10, 0), null))]);

    private static CheckReport Failure(CheckResult error) =>
        CheckReport.For(new(CliSource.Path, null, false, false), Program.VersionNumber) with { Result = error };

    [Fact]
    public async Task HandoffAndSavedSwitchControlTheWorkersIndependentlyOfOverview()
    {
        var runs = new List<Source>();
        var saves = new List<PluginSelection>();
        var reading = new Reading().Success(Snapshot(), null);
        int renders = 0;
        Source Create(TokenModules modules, bool account)
        {
            var run = new Source(account);
            runs.Add(run);
            return run;
        }

        int id = PluginOption.TokenActivity.Id;
        await using (var plugins = new MacPanelPlugins(0, saves.Add, _ => Assert.Fail()))
        {
            plugins.Publish(new());
            Assert.Null(plugins.Tokens(Now));
            plugins.StartTokens(Create, () => renders++);
            var local = Assert.Single(runs);
            Assert.False(local.Account);
            plugins.Publish(reading);
            Assert.True(local.Stopped);
            var current = runs[1];
            Assert.True(current.Account);
            current.Push(Usage(81));
            Assert.Equal(1, renders);
            plugins.Publish(reading);
            var (chart, selection) = plugins.Tokens(Now)!.Value;
            Assert.Equal("81", chart.Metrics[0].Value);
            Assert.Same(chart, plugins.Tokens(Now.AddSeconds(30))!.Value.History);
            Assert.NotSame(chart, plugins.Tokens(Now.AddDays(1))!.Value.History);
            selection.Select(chart, 8);
            plugins.SetEnabled(PluginOption.Overview.Id, false);
            Assert.False(current.Stopped);
            Assert.Null(plugins.Overview(Now));
            Assert.Same(selection, plugins.Tokens(Now)!.Value.Selection);
            plugins.SetEnabled(id, false);
            Assert.Null(plugins.Tokens(Now));
            Assert.True(current.Stopped);
            plugins.Catalog.RequestRefresh();
            plugins.Publish(reading);
            Assert.Equal(0, current.Refreshes);
            Assert.Equal(2, runs.Count);
        }

        Assert.Equal([1, 5], saves.Select(save => save.DisabledMask));
        await using var restored = new MacPanelPlugins(saves[^1].DisabledMask, saves.Add, _ => Assert.Fail());
        restored.StartTokens(Create, () => renders++);
        restored.Publish(reading);
        Assert.Null(restored.Tokens(Now));
        Assert.Equal(2, runs.Count);
        restored.SetEnabled(id, true);
        Assert.True(runs[2].Account);
        Assert.Equal("—", restored.Tokens(Now)!.Value.History.Metrics[0].Value);
        Assert.Equal(1, saves[^1].DisabledMask);
        Assert.Null(restored.Overview(Now));
        await restored.DisposeAsync();
        Assert.True(runs[2].Stopped);
    }

    [Fact]
    public async Task CreditDetailsShareOneReadingAndKeepTheTokenDateAndWorkerAcrossNavigation()
    {
        var runs = new List<Source>();
        await using var plugins = new MacPanelPlugins(0, _ => { }, _ => Assert.Fail());
        var snapshot = Snapshot() with { ReadOnlyDetails = new(null, null, new(3, []), []) };
        var reading = new Reading().Success(snapshot, null);
        plugins.Publish(reading);
        plugins.StartTokens((_, allow) => { runs.Add(new(allow)); return runs[^1]; }, () => { });
        var source = Assert.Single(runs);
        source.Push(Usage(123));
        plugins.Publish(reading);
        var (history, selection) = plugins.Tokens(Now)!.Value;
        selection.Select(history, 11);
        selection.Summary = true;

        for (int i = 0; i < 3; i++)
        {
            CheckBounds(CreditPanel.Build(plugins.Credits!, Quota, Now));
            plugins.SetEnabled(PluginOption.CreditsAndLimits.Id, false);
            Assert.Null(plugins.Credits);
            plugins.SetEnabled(PluginOption.CreditsAndLimits.Id, true);
            Assert.Same(snapshot.ReadOnlyDetails, plugins.Credits);
        }
        plugins.Publish(reading.Success(snapshot, null));
        var returned = plugins.Tokens(Now)!.Value;
        Assert.Same(history, returned.History);
        Assert.True(returned.Selection.Summary);
        Assert.Equal(11, returned.Selection.Index(returned.History));
        Assert.Single(runs);
        Assert.False(source.Stopped);
        Assert.Equal(0, source.Refreshes);
    }

    [Fact]
    public async Task QuotaRefreshDoesNotReuseOrDuplicateHistoryForAnotherIdentity()
    {
        var runs = new List<Source>();
        await using var plugins = new MacPanelPlugins(0, _ => Assert.Fail(), _ => Assert.Fail());
        var reading = new Reading().Success(Snapshot(), null);
        plugins.Publish(reading);
        plugins.StartTokens((_, allow) => { runs.Add(new(allow)); return runs[^1]; }, () => { });
        void Render(Reading update, string expected)
        {
            plugins.Publish(update);
            Assert.Equal(expected, plugins.Tokens(Now)!.Value.History.Metrics[0].Value);
        }

        var first = Assert.Single(runs);
        first.Push(Usage(10));
        Render(reading = reading.Success(Snapshot(), null), "10");
        Assert.Single(runs);
        Assert.Equal(0, first.Refreshes);
        plugins.RequestRefreshAfterQuota();
        Render(reading with { Refreshing = true }, "10");
        Assert.Equal(0, first.Refreshes);
        Render(reading = reading.Success(Snapshot(), null), "10");
        Assert.Equal(1, first.Refreshes);
        plugins.RequestRefreshAfterQuota();
        Render(reading = reading.Failure(Failure(CheckResult.Throttled)), "10");
        Render(reading = reading.Success(Snapshot(), null), "10");
        Assert.Equal(1, first.Refreshes);
        plugins.RequestRefreshAfterQuota();
        first.Push(Usage(11));
        Render(reading = reading.Success(Snapshot("b"), null), "—");
        Assert.True(first.Stopped);
        Assert.Equal(2, runs.Count);
        Assert.Equal(0, runs[1].Refreshes);
        first.Push(Usage(12));
        Render(reading, "—");
        runs[1].Push(Usage(20));
        Render(reading, "20");
        // A sign-out and immediate return may arrive on the same UI tick.
        Render(reading = reading.Failure(Failure(CheckResult.SignIn)).Success(Snapshot("b"), null), "—");
        Assert.True(runs[1].Stopped);
        runs[2].Push(Usage(30));
        Render(reading, "30");
        Render(reading = reading.Failure(Failure(CheckResult.SignIn)), "—");
        Assert.False(runs[3].Account);
        Render(reading = reading.Success(Snapshot(null), null), "—");
        Assert.True(runs[4].Account);
        runs[4].Push(Usage(40));
        Render(reading, "40");
        Render(reading = reading.Success(Snapshot(null), null), "—");
        Assert.True(runs[4].Stopped);
        runs[4].Push(Usage(41));
        Render(reading, "—");
        runs[5].Push(Usage(50));
        Render(reading, "50");
        // Changing the executable clears the reading, even if the new one has the same key.
        Render(reading = reading.Success(Snapshot("known"), null), "—");
        runs[6].Push(Usage(60));
        Render(reading, "60");
        Render(reading = new Reading().Success(Snapshot("known"), null), "—");
        Assert.True(runs[6].Stopped);
        runs[6].Push(Usage(61));
        Render(reading, "—");
        runs[7].Push(Usage(70));
        Render(reading, "70");
    }

    [Fact]
    public async Task EnablingDuringAnOutageWaitsForFreshQuotaAndThenStartsHistoryOnce()
    {
        var runs = new List<Source>();
        int id = PluginOption.TokenActivity.Id;
        await using var plugins = new MacPanelPlugins(id, _ => { }, _ => Assert.Fail());
        plugins.StartTokens((_, allow) => { runs.Add(new(allow)); return runs[^1]; }, () => { });
        var reading = new Reading().Success(Snapshot(), null);
        plugins.Publish(reading);
        plugins.Publish(reading = reading.Failure(Failure(CheckResult.Network)));
        plugins.SetEnabled(id, true);
        Assert.False(Assert.Single(runs).Account);
        plugins.Publish(reading with { Refreshing = true });
        Assert.Single(runs);
        plugins.Publish(reading = reading.Success(Snapshot(), null));
        plugins.Publish(reading);
        Assert.True(runs[0].Stopped);
        Assert.True(runs[1].Account);
        Assert.Equal(2, runs.Count);
    }

    [Fact]
    public async Task RapidReenableWaitsForOldWorkersAndDropsCallbacksQueuedDuringStop()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new Source(true, release.Task);
        var next = new Source(true);
        int created = 0;
        await using var plugins = new MacPanelPlugins(0, _ => { }, _ => Assert.Fail());
        var reading = new Reading().Success(Snapshot(), null);
        plugins.Publish(reading);
        plugins.StartTokens((_, _) => ++created == 1 ? old : next,
            () => { if (release.Task.IsCompleted) restart.TrySetResult(); });
        try
        {
            old.Push(Usage(91));
            plugins.SetEnabled(PluginOption.TokenActivity.Id, false);
            plugins.SetEnabled(PluginOption.TokenActivity.Id, true);
            plugins.Publish(reading);
            Assert.Equal(1, created);
            Assert.Equal("—", plugins.Tokens(Now)!.Value.History.Metrics[0].Value);
        }
        finally { release.SetResult(); }
        await restart.Task.WaitAsync(TimeSpan.FromSeconds(5));
        plugins.Publish(reading);
        Assert.Equal(2, created);
        next.Push(Usage(92));
        old.Push(Usage(93));
        plugins.Publish(reading);
        Assert.Equal("92", plugins.Tokens(Now)!.Value.History.Metrics[0].Value);
    }

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(4, false, false)]
    [InlineData(8, true, true)]
    [InlineData(12, false, true)]
    public async Task SavedTokenModulesShareOneWorkerAndOneRefreshAfterHandoff(int mask, bool activity, bool analysis)
    {
        var runs = new List<(TokenModules Modules, Source Worker)>();
        var reading = new Reading().Success(Snapshot(), null);
        await using var plugins = new MacPanelPlugins(mask, _ => Assert.Fail(), _ => Assert.Fail());
        plugins.Publish(reading);
        Assert.Null(plugins.Tokens(Now));
        Assert.Null(plugins.Analysis(Now));
        int renders = 0;
        plugins.StartTokens((modules, allow) =>
        {
            var worker = new Source(allow);
            runs.Add((modules, worker));
            return worker;
        }, () => renders++);
        plugins.RequestRefreshAfterQuota();
        plugins.Publish(reading);
        Assert.Equal(activity, plugins.Tokens(Now).HasValue);
        Assert.Equal(analysis, plugins.Analysis(Now) != null);
        if (!activity && !analysis)
        {
            Assert.Empty(runs);
            return;
        }

        var (requested, source) = Assert.Single(runs);
        Assert.Equal(new TokenModules(activity, analysis), requested);
        Assert.Equal(activity, source.Account);
        Assert.Equal(1, source.Refreshes);
        source.Push(activity ? Usage(900) : null, analysis ? Analysis(25) : null);
        Assert.Equal(1, renders);
        plugins.Publish(reading);
        Assert.Equal(activity ? "900" : null, plugins.Tokens(Now)?.History.Metrics[0].Value);
        Assert.Equal(analysis ? .25 : (double?)null, plugins.Analysis(Now)?.HitFraction);
        Assert.Single(runs);
    }

    [Fact]
    public async Task AnalysisOnlyKeepsItsLocalWorkerAndRangeAcrossAccountChangesAndFailedRefreshes()
    {
        var runs = new List<Source>();
        var reading = new Reading();
        await using var plugins = new MacPanelPlugins(12, _ => Assert.Fail(), _ => Assert.Fail());
        plugins.StartTokens((_, allow) => { runs.Add(new(allow)); return runs[^1]; }, () => { });
        var local = Assert.Single(runs);
        Assert.False(local.Account);
        local.Push(null, Analysis(25));
        plugins.Publish(reading = reading.Success(Snapshot(), null));
        plugins.SelectAnalysisRange(UsageAnalysisRange.Last7Days);
        plugins.SelectAnalysisRange((UsageAnalysisRange)(-1));
        plugins.RequestRefreshAfterQuota();
        plugins.Publish(reading with { Refreshing = true });
        Assert.Equal(0, local.Refreshes);
        plugins.Publish(reading = reading.Failure(Failure(CheckResult.SignIn)));
        Assert.Equal(1, local.Refreshes);
        Assert.Equal(.25, plugins.Analysis(Now)!.HitFraction);
        local.Push(null, Analysis(75));
        plugins.Publish(reading = reading.Success(Snapshot("b"), null));
        plugins.Publish(reading.Success(Snapshot(null), null));
        Assert.Single(runs);
        Assert.False(local.Stopped);
        Assert.Null(plugins.Tokens(Now));
        Assert.Equal(.75, plugins.Analysis(Now)!.HitFraction);
        Assert.Equal(UsageAnalysisRange.Last7Days, plugins.Analysis(Now)!.Range);
    }

    [Fact]
    public async Task SwitchingTokenModulesResetsOnlyDisabledSelectionsAndReleasesLocalDataAtLastStop()
    {
        var runs = new List<Source>();
        var reading = new Reading().Success(Snapshot(), null);
        int released = 0;
        await using var plugins = new MacPanelPlugins(8, _ => { }, _ => Assert.Fail());
        plugins.Publish(reading);
        plugins.StartTokens((_, allow) => { runs.Add(new(allow)); return runs[^1]; }, () => { }, () => released++);
        var (history, selection) = plugins.Tokens(Now)!.Value;
        selection.Select(history, 9);
        selection.Summary = true;
        plugins.SelectAnalysisRange(UsageAnalysisRange.Last28Days);
        var first = Assert.Single(runs);
        first.Push(Usage(900), Analysis(30));
        plugins.SetEnabled(PluginOption.UsageAnalysis.Id, false);
        plugins.Publish(reading);
        Assert.Null(plugins.Analysis(Now));
        Assert.Same(selection, plugins.Tokens(Now)!.Value.Selection);
        Assert.True(selection.Summary);
        Assert.Equal(9, selection.Index(plugins.Tokens(Now)!.Value.History));
        plugins.SetEnabled(PluginOption.UsageAnalysis.Id, true);
        Assert.Equal(UsageAnalysisRange.Today, plugins.Analysis(Now)!.Range);
        Assert.Null(plugins.Analysis(Now)!.HitFraction);
        plugins.SelectAnalysisRange(UsageAnalysisRange.Last7Days);
        plugins.SetEnabled(PluginOption.TokenActivity.Id, false);
        Assert.Null(plugins.Tokens(Now));
        Assert.Equal(UsageAnalysisRange.Last7Days, plugins.Analysis(Now)!.Range);
        Assert.False(runs[^1].Account);
        Assert.Equal(0, released);
        runs[^1].Push(null, Analysis(50));
        plugins.Publish(reading);
        Assert.Equal(.5, plugins.Analysis(Now)!.HitFraction);
        plugins.SetEnabled(PluginOption.UsageAnalysis.Id, false);
        Assert.All(runs, run => Assert.True(run.Stopped));
        Assert.Equal(1, released);
        Assert.Null(plugins.Analysis(Now));
        plugins.SetEnabled(PluginOption.TokenActivity.Id, true);
        var restarted = plugins.Tokens(Now)!.Value;
        Assert.True(runs[^1].Account);
        Assert.False(restarted.Selection.Summary);
        Assert.Equal(27, restarted.Selection.Index(restarted.History));
        Assert.Equal("—", restarted.History.Metrics[0].Value);
    }

    [Fact]
    public async Task SwitchingAnalysisOnTheLiveMonitorKeepsAccountHistoryAndRejectsQueuedAnalysis()
    {
        var reading = new Reading().Success(Snapshot(), null);
        var changes = Channel.CreateUnbounded<int>();
        var secondRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var plugins = new MacPanelPlugins(0, _ => { }, _ => Assert.Fail());
        int monitors = 0, accounts = 0, analyses = 0;
        IAccountTokenSource CreateAccount()
        {
            Interlocked.Increment(ref accounts);
            return new AccountHistory();
        }
        LocalTokenReading Read(DateOnly first, DateOnly last, bool chart, bool analysis, CancellationToken token)
        {
            int attempt = analysis ? Interlocked.Increment(ref analyses) : 0;
            if (attempt == 2)
            {
                secondRead.TrySetResult();
                resume.Wait(token);
            }
            return new(QuotaSource.Codex, chart ? [new(last.AddDays(-1), 17), new(last, 45)] : [],
                analysis ? Analysis(attempt == 1 ? 25 : 75) : null);
        }
        plugins.Publish(reading);
        plugins.StartTokens((modules, allow) =>
        {
            monitors++;
            return new TokenActivityMonitor(QuotaSource.Codex, modules, allow ? CreateAccount : null, Read,
                new TokenClock(), Timeout.InfiniteTimeSpan);
        }, () => changes.Writer.TryWrite(Volatile.Read(ref analyses)));

        async Task RenderUntilAsync(Func<bool> ready)
        {
            while (!ready())
            {
                await changes.Reader.ReadAsync(timeout.Token);
                plugins.Publish(reading);
            }
        }
        TokenHistory Chart() => plugins.Tokens(Now)!.Value.History;
        void CheckHistory()
        {
            Assert.Equal("900", Chart().Metrics[0].Value);
            Assert.Equal(Strings.Format("Token_Count", "0"), Chart().Days[^1].Value);
            Assert.Equal(Strings.Format("Token_Count", "17"), Chart().Days[^2].Value);
        }

        await RenderUntilAsync(() => Chart().Metrics[0].Value == "900" && Chart().Days[^2].Fraction == 1);
        CheckHistory();
        int id = PluginOption.UsageAnalysis.Id;
        try
        {
            plugins.SetEnabled(id, true);
            CheckHistory();
            // Leave the first analysis queued on the UI thread until the next
            // opt-in. Block its replacement to expose any stale intermediate data.
            while (await changes.Reader.ReadAsync(timeout.Token) < 1) { }
            plugins.SetEnabled(id, false);
            Assert.Null(plugins.Analysis(Now));
            CheckHistory();
            plugins.SetEnabled(id, true);
            await secondRead.Task.WaitAsync(timeout.Token);
            plugins.Publish(reading);
            Assert.Null(plugins.Analysis(Now)!.HitFraction);
            CheckHistory();
        }
        finally { resume.Set(); }
        await RenderUntilAsync(() => plugins.Analysis(Now)!.HitFraction != null);
        Assert.Equal(.75, plugins.Analysis(Now)!.HitFraction);
        CheckHistory();
        Assert.Equal(1, monitors);
        Assert.Equal(1, Volatile.Read(ref accounts));
    }

    private sealed class AccountHistory : IAccountTokenSource
    {
        public Task<TokenActivitySummary?> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<TokenActivitySummary?>(Usage(900) with { DailyUsage = [new(Today, 0)] });
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TokenClock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => new(Today.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
    }

    [Fact]
    public async Task SharedFeedRejectsRetiredAccountAndForeignReadingsForBothModules()
    {
        var runs = new List<Source>();
        var reading = new Reading().Success(Snapshot(), null);
        await using var plugins = new MacPanelPlugins(8, _ => Assert.Fail(), _ => Assert.Fail());
        plugins.Publish(reading);
        plugins.StartTokens((_, allow) => { runs.Add(new(allow)); return runs[^1]; }, () => { });
        var original = Assert.Single(runs);
        original.Push(Usage(10), Analysis(25));
        plugins.Publish(reading);
        Assert.Equal(.25, plugins.Analysis(Now)!.HitFraction);
        original.Push(Usage(11), Analysis(35));
        plugins.Publish(reading = reading.Success(Snapshot("b"), null));
        Assert.True(original.Stopped);
        Assert.Equal("—", plugins.Tokens(Now)!.Value.History.Metrics[0].Value);
        Assert.Null(plugins.Analysis(Now)!.HitFraction);
        runs[^1].Push(Usage(20), Analysis(50));
        original.Push(Usage(12), Analysis(45));
        plugins.Publish(reading);
        Assert.Equal("20", plugins.Tokens(Now)!.Value.History.Metrics[0].Value);
        Assert.Equal(.5, plugins.Analysis(Now)!.HitFraction);
        runs[^1].Push(Usage(30), Analysis(75) with { Source = QuotaSource.Antigravity });
        plugins.Publish(reading);
        Assert.Equal("—", plugins.Tokens(Now)!.Value.History.Metrics[0].Value);
        Assert.Null(plugins.Analysis(Now)!.HitFraction);
    }

    [Fact]
    public async Task TurningOffCodexDuringAModuleChangeCancelsTheRestartAndClearsAnalysisOnReturn()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new Source(true, release.Task);
        var reading = new Reading().Success(Snapshot(), null);
        int created = 0;
        await using var plugins = new MacPanelPlugins(8, _ => { }, _ => Assert.Fail());
        plugins.Publish(reading);
        Task stopped;
        try
        {
            plugins.StartTokens((_, allow) => ++created == 1 ? old : new Source(allow), () => { });
            plugins.SelectAnalysisRange(UsageAnalysisRange.Last28Days);
            old.Push(Usage(70), Analysis(25));
            plugins.Publish(reading);
            Assert.Equal(.25, plugins.Analysis(Now)!.HitFraction);
            plugins.SetEnabled(PluginOption.TokenActivity.Id, false);
            Assert.True(old.Stopped);
            old.Push(Usage(71), Analysis(30));
            stopped = plugins.DisposeAsync().AsTask();
            Assert.False(stopped.IsCompleted);
            Assert.Null(plugins.Analysis(Now));
            Assert.Null(plugins.Tokens(Now));
        }
        finally { release.SetResult(); }
        await stopped.WaitAsync(TimeSpan.FromSeconds(5));
        plugins.Publish(reading);
        Assert.Equal(1, created);

        // The source switch creates a fresh catalog from the saved switches only.
        await using var restored = new MacPanelPlugins(plugins.Catalog.Selection.DisabledMask,
            _ => Assert.Fail(), _ => Assert.Fail());
        restored.Publish(reading);
        Assert.Null(restored.Analysis(Now));
        var local = new Source(false);
        restored.StartTokens((_, _) => local, () => { });
        Assert.Equal(UsageAnalysisRange.Today, restored.Analysis(Now)!.Range);
        Assert.Null(restored.Analysis(Now)!.HitFraction);
        local.Push(null, Analysis(80));
        old.Push(Usage(72), Analysis(35));
        restored.Publish(reading);
        Assert.Equal(.8, restored.Analysis(Now)!.HitFraction);
    }

    internal sealed class Source(bool account, Task? stop = null) : IDataSource<TokenReadings>
    {
        private Action<TokenReadings>? _publish;
        internal bool Account { get; } = account;
        internal bool Stopped { get; private set; }
        internal int Refreshes { get; private set; }
        public void Start(Action<TokenReadings> publish) => _publish = publish;
        public void RequestRefresh() => Refreshes++;
        internal void Push(TokenActivitySummary? summary, UsageAnalysisSnapshot? analysis = null) =>
            _publish!(new(summary, analysis));
        public ValueTask DisposeAsync()
        {
            Stopped = true;
            return new(stop ?? Task.CompletedTask);
        }
    }

    [Fact]
    public void HistoryShowsFourWeeksInOneStyleWithAccountOnlyMetrics()
    {
        var yesterday = Today.AddDays(-1);
        var account = Usage(1200) with { DailyUsage = [new(Today, 0), new(yesterday, 100)] };
        var mixed = TokenActivitySummary.CombineDailyUsage(account,
            [new(Today, 42), new(yesterday, 200), new(Today.AddDays(-3), 100)], Today);
        var chart = TokenHistory.From(mixed, Today);
        Assert.Equal(28, chart.Days.Length);
        Assert.Equal(28, chart.Days.Select(day => day.DateLabel).Distinct().Count());
        Assert.Equal("12/7", chart.Days[0].Tick);
        Assert.Equal("1/3", chart.Days[^1].Tick);
        Assert.Equal(MacText.Text("今天", "Today"), chart.Days[^1].DateLabel);
        Assert.Equal(Strings.Format("Token_Count", "0"), chart.Days[^1].Value);
        Assert.Equal("—", chart.Days[^3].Value);
        Assert.Equal(0, chart.Days[^1].Fraction);
        Assert.Equal(0, chart.Days[^3].Fraction);
        Assert.Equal(1, chart.Days[^4].Fraction);
        Assert.Equal(chart.Days[^4].Value, chart.Days[^2].Value);
        Assert.Equal(chart.Days[^4].Fraction, chart.Days[^2].Fraction);
        Assert.DoesNotContain(Strings.Get("Token_ChartSourceAccount"), chart.Days[^2].Tooltip);
        Assert.DoesNotContain(Strings.Get("Token_ChartSourceLocal"), chart.Days[^4].Tooltip);
        Assert.Contains("100%", chart.Days[^4].Tooltip);
        Assert.Equal([1200.ToString("N0", CultureInfo.CurrentCulture), "—", "—", "—", "—"],
            chart.Metrics.Select(metric => metric.Value));
        var local = TokenHistory.From(TokenActivitySummary.CombineDailyUsage(null, [new(Today, 42)], Today), Today);
        Assert.Equal(1, local.Days[^1].Fraction);
        Assert.All(local.Metrics, metric => Assert.Equal("—", metric.Value));
    }

    [Fact]
    public void WholeCellsPreviewUntilExitOrReleaseAndDatesSurviveMidnight()
    {
        var chart = TokenHistory.From(null, Today);
        var selection = new TokenSelection();
        Assert.Equal(27, selection.Index(chart));
        for (int i = 0; i < 28; ++i)
        {
            selection.Pointer(chart, TokenPointer.Move, i * 11 + .1, 308);
            Assert.Equal(i, selection.Index(chart));
            selection.Pointer(chart, TokenPointer.Move, i * 11 + 10.99, 308);
            Assert.Equal(i, selection.Index(chart));
            Assert.Equal(27, selection.PinnedIndex(chart));
        }
        selection.Select(chart, 22);
        selection.Pointer(chart, TokenPointer.Move, 4, 308);
        Assert.Equal(0, selection.Index(chart));
        selection.Pointer(chart, TokenPointer.Exit, 0, 308);
        Assert.Equal(22, selection.Index(chart));
        selection.Pointer(chart, TokenPointer.Down, 33, 308);
        selection.Pointer(chart, TokenPointer.Drag, 145, 308);
        selection.Pointer(chart, TokenPointer.Exit, 0, 308);
        Assert.Equal(13, selection.Index(chart));
        Assert.Equal(22, selection.PinnedIndex(chart));
        selection.Pointer(chart, TokenPointer.Up, 12 * 11 + 1, 308);
        Assert.Equal(12, selection.PinnedIndex(chart));
        var tomorrow = TokenHistory.From(null, Today.AddDays(1));
        Assert.Equal(11, selection.Index(tomorrow));
        selection.Pointer(chart, TokenPointer.Down, 33, 308);
        selection.Pointer(chart, TokenPointer.Up, -50, 308);
        Assert.Equal(0, selection.Index(chart));
        Assert.Equal(27, selection.Index(tomorrow));
        selection.Pointer(chart, TokenPointer.Down, 33, 308);
        selection.Pointer(chart, TokenPointer.Up, 400, 308);
        Assert.Equal(27, selection.Index(chart));
        Assert.Equal(27, selection.Index(tomorrow));
        selection.Select(chart, -1);
        Assert.Equal(0, selection.Index(chart));
        selection.Select(chart, 28);
        Assert.Equal(27, selection.Index(chart));
        selection.Pointer(chart, TokenPointer.Down, 3, 308);
        selection.CancelPreview();
        selection.Pointer(chart, TokenPointer.Up, 55, 308);
        Assert.Equal(27, selection.Index(chart));
    }

    [Theory]
    [InlineData(0, false, 600, 6)]
    [InlineData(1, false, 280, 4)]
    [InlineData(1, true, 250, 3)]
    [InlineData(2, false, 200, 2)]
    [InlineData(2, true, 160, 1)]
    public void TheSessionListUsesItsOwnViewportRegardlessOfHomeModules(int rows, bool warning, int height, int expected)
    {
        var panel = Quota with { Rows = rows == 0 ? null : Enumerable.Repeat(Weekly, rows).ToArray(),
            Warning = warning ? "Check the connection" : "" };
        using var sessions = new MacSessionList(() => { });
        sessions.Update(new() { Sessions = Enumerable.Range(0, 11).Select(i =>
            new CodexSessionActivity($"s-{i}", "turn", CodexTurnStatus.Running)).ToArray() }, Now);
        var chart = TokenHistory.From(null, Today);
        var home = PanelLayout.Build(panel, new(), false, null, false,
            activity: new() { Sessions = sessions.Sessions }, tokens: (chart, new()), availableHeight: height);
        CheckBounds(home);
        Assert.True(Button(home, Command.Sessions).Enabled);
        var tokens = Assert.Single(home.Parts.OfType<TokenPanel>());
        Assert.All(home.Parts.OfType<Meter>(), meter => Assert.True(meter.Bounds.Y < tokens.Bounds.Y));
        var seen = new HashSet<string>();
        for (var number = 0; number < 11; number += expected)
        {
            var page = PanelLayout.Sessions(size => sessions.Page(Now, true, size), height, false);
            CheckBounds(page);
            Assert.Empty(page.Parts.OfType<TokenPanel>());
            Assert.Equal(Math.Min(expected, 11 - number), page.Parts.OfType<SessionDot>().Count());
            foreach (var title in page.Parts.OfType<Caption>().Where(c => c.Style == LabelStyle.Session))
                Assert.True(seen.Add(title.Value));
            if (number + expected >= 11) Assert.False(Button(page, Command.NextSessions).Enabled);
            else sessions.Move(1);
        }
        Assert.Equal(11, seen.Count);
        var settings = PanelLayout.Build(panel, new(), true, null, false, tokens: (chart, new()));
        Assert.Empty(settings.Parts.OfType<TokenPanel>());
    }

    [Fact]
    public void TimeAndUsageCanChangeInPlaceWhileTheUserIsChoosingADay()
    {
        var selection = new TokenSelection();
        var history = TokenHistory.From(Usage(3), Today);
        selection.Select(history, 17);
        var initial = PanelLayout.Build(Quota, new(Refreshing: false), false, null, false, tokens: (history, selection));
        var refreshing = PanelLayout.Build(Quota, new(Refreshing: true), false, null, false, tokens: (history, selection));
        Assert.True(refreshing.CanUpdateInPlace(initial));
        Assert.False(Button(refreshing, Command.Refresh).Enabled);
        var updated = PanelLayout.Build(Quota with { Rows = [Weekly with { Weekly = new(20, 30.01) }] },
            new(Refreshing: false), false, null, false, tokens: (TokenHistory.From(Usage(5), Today), selection));
        Assert.True(updated.CanUpdateInPlace(refreshing));
        Assert.True(Button(updated, Command.Refresh).Enabled);
        var panel = Assert.Single(updated.Parts.OfType<TokenPanel>());
        Assert.Equal(17, panel.Selection.Index(panel.History));
        Assert.False(PanelLayout.Build(Quota, new(), false, null, false).CanUpdateInPlace(initial));
    }
}
