using System.Globalization;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Diagnostics;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Mac.Views;
using StellaTide.MacCheck;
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

    private static CheckReport Failure(CheckResult error) =>
        CheckReport.For(new(CliSource.Path, null, false, false), Program.VersionNumber) with { Result = error };

    [Fact]
    public async Task HandoffAndSavedSwitchControlTheWorkersIndependentlyOfOverview()
    {
        var runs = new List<Source>();
        var saves = new List<PluginSelection>();
        var reading = new Reading().Success(Snapshot(), null);
        int renders = 0;
        Source Create(bool account)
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
        plugins.StartTokens(allow => { runs.Add(new(allow)); return runs[^1]; }, () => { });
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
        plugins.StartTokens(allow => { runs.Add(new(allow)); return runs[^1]; }, () => { });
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
        plugins.StartTokens(allow => { runs.Add(new(allow)); return runs[^1]; }, () => { });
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
        plugins.StartTokens(_ => ++created == 1 ? old : next,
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

    internal sealed class Source(bool account, Task? stop = null) : IDataSource<TokenActivitySummary?>
    {
        private Action<TokenActivitySummary?>? _publish;
        internal bool Account { get; } = account;
        internal bool Stopped { get; private set; }
        internal int Refreshes { get; private set; }
        public void Start(Action<TokenActivitySummary?> publish) => _publish = publish;
        public void RequestRefresh() => Refreshes++;
        internal void Push(TokenActivitySummary? summary) => _publish!(summary);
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
