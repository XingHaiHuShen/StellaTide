using System.Globalization;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Mac.Views;
using StellaTide.Views.ViewModels;
using static StellaTide.Mac.Tests.PanelLayoutChecks;

namespace StellaTide.Mac.Tests;

[Collection(nameof(MacLocalizationTests))]
public sealed class UsageAnalysisPanelTests
{
    private static readonly DateOnly Today = new(2030, 12, 28);
    private static readonly QuotaPanel Quota = new("75%", "", "", "Updated", "", null, MenuMode.Weekly, []);

    internal static UsageAnalysisPresentation Sample(UsageAnalysisRange range)
    {
        var snapshot = new UsageAnalysisSnapshot(QuotaSource.Codex, UsageAnalysisScope.Local, Today,
        [
            new DailyUsageAnalysis(Today, TokenSourceProfile.Codex.Analyze(new(105000, 100000, 80000, 0, 5000, 1200), "gpt-6.3-astra")),
            new DailyUsageAnalysis(Today.AddDays(-5), TokenSourceProfile.Codex.Analyze(new(4000, 3000, 0, 0, 1000, 300), "unknown"))
        ]);
        return UsageAnalysisPresentation.From(snapshot, range, Today);
    }

    private static UsageAnalysisSnapshot AntigravitySnapshot() =>
        new(QuotaSource.Antigravity, UsageAnalysisScope.Local, Today,
            [new DailyUsageAnalysis(Today, TokenSourceProfile.Antigravity.Analyze(new(2000, 1600, 400, null, 400, null), null))]);

    internal static UsageAnalysisPresentation AntigravitySample(UsageAnalysisRange range) =>
        UsageAnalysisPresentation.From(AntigravitySnapshot(), range, Today, QuotaSource.Antigravity);

    private static PanelLayout Home(UsageAnalysisPresentation? analysis, SourcePanelState? state = null,
        (TokenHistory History, TokenSelection Selection)? tokens = null) =>
        PanelLayout.Build(Quota, new(Refreshing: false), false, null, false,
            sources: state, analysis: analysis, tokens: tokens);

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void AnalysisAloneShowsAllLocalMetricsAndKeepsTheRangeControlInPlace(string language)
    {
        using var restore = new RestoreMacCulture();
        MacLocalization.Apply(CultureInfo.GetCultureInfo(language), CultureInfo.InvariantCulture);
        var current = Home(UsageAnalysisPresentation.From(null, UsageAnalysisRange.Today, Today));
        var first = Assert.Single(current.Parts.OfType<AnalysisRangePicker>());
        Assert.Equal(0, first.Selected);
        Assert.Null(first.Selection(-1));
        Assert.Null(first.Selection(3));
        Assert.Null(Assert.Single(current.Parts.OfType<AnalysisHitBar>()).Fraction);
        Assert.Contains(current.Parts, p => p is Caption { Value: "—", Style: LabelStyle.Value });

        foreach (var (index, range) in new[] { UsageAnalysisRange.Today, UsageAnalysisRange.Last7Days,
            UsageAnalysisRange.Last28Days }.Index())
        {
            var analysis = Sample(range);
            var page = Home(analysis);
            CheckBounds(page);
            Assert.True(page.CanUpdateInPlace(current));
            Assert.DoesNotContain(page.Parts, p => p is TokenPanel or Control { Action: Command.PluginSettings });
            var picker = Assert.Single(page.Parts.OfType<AnalysisRangePicker>());
            Assert.Equal(analysis.HitFraction, Assert.Single(page.Parts.OfType<AnalysisHitBar>()).Fraction);
            Assert.Equal(index, picker.Selected);
            Assert.Equal(range, first.Selection(index));
            Assert.Equal(page.Parts.IndexOf(picker), PanelViewport.RestoredFocus(page, first));
            Assert.Equal((analysis.TodayLabel, analysis.WeekLabel, analysis.PeriodLabel),
                (picker.Today, picker.Week, picker.Period));

            var labels = page.Parts.OfType<Caption>().ToArray();
            foreach (var text in new[] { analysis.Title, analysis.ScopeNote, analysis.HitRateLabel, analysis.HitRate,
                $"{analysis.Coverage}\n{analysis.Assumptions}" })
                Assert.Contains(labels, c => c.Value == text);
            Assert.Equal(8, analysis.Metrics.Count);
            foreach (var metric in analysis.Metrics)
            {
                var label = Assert.Single(labels, c => c.Value == metric.Label);
                Assert.Contains(labels, c => c.Right && c.Bounds.Y == label.Bounds.Y && c.Value == metric.Value);
            }
            current = page;
        }
    }

    [Fact]
    public void AnalysisFollowsTheChartInAScrollingDocumentWithoutChangingThePinnedDay()
    {
        var history = TokenHistory.From(null, Today);
        var selection = new TokenSelection();
        selection.Select(history, 11);
        var first = Home(Sample(UsageAnalysisRange.Today), tokens: (history, selection));
        var next = Home(Sample(UsageAnalysisRange.Last28Days), tokens: (history, selection));
        CheckDocumentBounds(next);
        Assert.True(next.Height > 600);
        Assert.Equal(600, PanelViewport.Height(next.Height, 600));
        Assert.True(next.CanUpdateInPlace(first));
        var chart = Assert.Single(next.Parts.OfType<TokenPanel>());
        Assert.Same(selection, chart.Selection);
        Assert.Equal(11, chart.Selection.Index(chart.History));
        var picker = Assert.Single(next.Parts.OfType<AnalysisRangePicker>());
        Assert.True(chart.Bounds.Y + chart.Bounds.Height < picker.Bounds.Y);
        Assert.True(picker.Bounds.Y < Button(next, Command.Quit).Bounds.Y);
    }

    [Fact]
    public void DisabledOrMismatchedSourcesDoNotShowAnalysisAndBusySourcesLockTheRange()
    {
        var analysis = Sample(UsageAnalysisRange.Today);
        var other = SourcePanelTests.BothSources;
        var codex = other with { Viewing = QuotaSource.Codex };
        foreach (var page in new[] { Home(null, codex), Home(null, other), Home(analysis, other),
            Home(AntigravitySample(UsageAnalysisRange.Today), codex),
            Home(analysis, other with { Preferences = new(false, false) }),
            PanelLayout.Build(Quota, new(), true, null, false, analysis: analysis) })
        {
            Assert.Empty(page.Parts.OfType<AnalysisRangePicker>());
            Assert.DoesNotContain(page.Parts.OfType<Caption>(), c => c.Value == analysis.Title);
        }
        var locked = Home(analysis, codex with { Busy = true });
        var picker = Assert.Single(locked.Parts.OfType<AnalysisRangePicker>());
        Assert.False(picker.Enabled);
        Assert.Null(picker.Selection(1));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    public void AntigravityKeepsItsOwnAnalysisBelowQuotaOrAnErrorAndWorksWithoutOverview(string language)
    {
        using var restore = new RestoreMacCulture();
        MacLocalization.Apply(CultureInfo.GetCultureInfo(language), CultureInfo.InvariantCulture);
        var both = SourcePanelTests.BothSources;
        var agy = both with { Preferences = new(false, true, QuotaSource.Antigravity) };
        var codex = Sample(UsageAnalysisRange.Today);
        var analysis = AntigravitySample(UsageAnalysisRange.Last7Days);
        var other = Home(codex, both with { Viewing = QuotaSource.Codex });
        var codexRange = Assert.Single(other.Parts.OfType<AnalysisRangePicker>());
        Assert.Equal(UsageAnalysisRange.Today, codexRange.Range);
        Assert.Equal(QuotaSource.Codex, codexRange.Source);
        var history = TokenHistory.From(null, Today);
        foreach (var state in new[] { both, agy, agy with { OverviewEnabled = false },
            agy with { Antigravity = new(Error: AntigravityError.NotFound) } })
        {
            var page = Home(analysis, state, (history, new()));
            CheckDocumentBounds(page);
            var range = Assert.Single(page.Parts.OfType<AnalysisRangePicker>());
            Assert.Equal(QuotaSource.Antigravity, range.Source);
            Assert.Equal(UsageAnalysisRange.Last7Days, range.Range);
            Assert.Equal(-1, PanelViewport.RestoredFocus(page, codexRange));
            Assert.Equal(.25, Assert.Single(page.Parts.OfType<AnalysisHitBar>()).Fraction);
            Assert.Contains(page.Parts.OfType<Caption>(), c => c.Value == analysis.ScopeNote);
            Assert.DoesNotContain(page.Parts.OfType<Caption>(), c => c.Value == codex.ScopeNote);
            Assert.Contains(page.Parts.OfType<Caption>(), c => c.Value == $"{analysis.Coverage}\n{analysis.Assumptions}");
            foreach (var metric in analysis.Metrics.Where(m => m.Money))
            {
                var label = Assert.Single(page.Parts.OfType<Caption>(), c => c.Value == metric.Label);
                Assert.Contains(page.Parts.OfType<Caption>(), c => c.Right && c.Bounds.Y == label.Bounds.Y && c.Value == "—");
            }
            Assert.DoesNotContain(page.Parts, p => p is TokenPanel or Control { Action: Command.PluginSettings });
            if (state.Antigravity.Error != null)
                Assert.True(Button(page, Command.Sources).Bounds.Y < range.Bounds.Y);
            else if (state.OverviewEnabled)
                Assert.True(page.Parts.OfType<Meter>().Last().Bounds.Y < range.Bounds.Y);
            else
                Assert.Empty(page.Parts.OfType<Meter>());
        }
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    public void AntigravityChartAndAnalysisCanBeShownTogetherOrSeparately(string language)
    {
        using var restore = new RestoreMacCulture();
        MacLocalization.Apply(CultureInfo.GetCultureInfo(language), CultureInfo.InvariantCulture);
        const QuotaSource source = QuotaSource.Antigravity;
        var both = SourcePanelTests.BothSources;
        var only = both with { Preferences = new(false, true, source) };
        var chart = new TokenChart(source);
        var reading = new LocalTokenReading(source, [new(Today.AddDays(-27), 42), new(Today, 2000)], AntigravitySnapshot());
        foreach (var state in new[] { both, only, only with { OverviewEnabled = false },
            only with { Antigravity = new(Error: AntigravityError.NotFound) } })
        foreach (var modules in new[] { new TokenModules(true, true), new(true, false), new(false, true), default })
        {
            var tokens = TokenSourceProfile.For(source).Project(modules, reading, Today).For(source);
            var analysis = modules.Analysis
                ? UsageAnalysisPresentation.From(tokens.Analysis, UsageAnalysisRange.Today, Today, source) : null;
            var page = Home(analysis, state, modules.Activity ? chart.Show(tokens.Activity, Today) : null);
            CheckDocumentBounds(page);
            var activity = page.Parts.OfType<TokenPanel>().SingleOrDefault();
            var range = page.Parts.OfType<AnalysisRangePicker>().SingleOrDefault();
            Assert.Equal(modules.Activity, activity != null);
            Assert.Equal(modules.Analysis, range != null);
            Assert.Equal(!state.OverviewEnabled && modules == default,
                page.Parts.Any(p => p is Control { Action: Command.PluginSettings }));
            if (activity == null) continue;
            if (range != null) Assert.True(activity.Bounds.Y + activity.Bounds.Height < range.Bounds.Y);
            if (state.Antigravity.Error != null) Assert.True(Button(page, Command.Sources).Bounds.Y < activity.Bounds.Y);
            else if (state.OverviewEnabled) Assert.True(page.Parts.OfType<Meter>().Last().Bounds.Y < activity.Bounds.Y);
            Assert.Equal(source, activity.History.Source);
            Assert.Equal(28, activity.History.Days.Length);
            Assert.Equal(1, activity.History.Days[^1].Fraction);
            Assert.Equal(42d / 2000, activity.History.Days[0].Fraction);
            Assert.Equal([Strings.Get("Token_WindowTotal"), Strings.Get("Token_WindowPeak"),
                Strings.Get("Token_WindowActive")], activity.History.Metrics.Select(m => m.Label));
            Assert.Equal([2042.ToString("N0", CultureInfo.CurrentCulture), 2000.ToString("N0", CultureInfo.CurrentCulture),
                Strings.Format("Token_Days", "2")], activity.History.Metrics.Select(m => m.Value));
        }
    }

    [Fact]
    public void EachSourceKeepsItsOwnDayAndSummaryAndOnlyReusesCompatibleCharts()
    {
        const QuotaSource source = QuotaSource.Antigravity;
        var codex = new TokenChart(QuotaSource.Codex);
        var local = new TokenChart(source);
        var account = codex.Show(new(9999, 100, 60, 5, 15, [new(Today, 10)]), Today);
        account.Selection.Select(account.History, 15);
        var initial = local.Show(null, Today);
        Assert.Equal(3, initial.History.Metrics.Length);
        Assert.All(initial.History.Metrics, metric => Assert.Equal("—", metric.Value));
        Assert.Equal(27, initial.Selection.Index(initial.History));
        initial.Selection.Select(initial.History, 8);
        initial.Selection.Summary = true;
        var window = TokenActivitySummary.LocalWindow([new(Today.AddDays(-27), 84), new(Today, 42)], Today);
        var filled = local.Show(window, Today);
        Assert.Same(filled.History, local.Show(window, Today).History);
        Assert.Same(initial.Selection, filled.Selection);
        Assert.True(filled.Selection.Summary);
        Assert.Equal(8, filled.Selection.Index(filled.History));
        Assert.Equal("126", filled.History.Metrics[0].Value);
        Assert.False(account.Selection.Summary);
        Assert.Equal(15, account.Selection.Index(account.History));
        Assert.Equal(5, account.History.Metrics.Length);
        Assert.Empty(Home(null, SourcePanelTests.BothSources with { Viewing = QuotaSource.Codex }, filled)
            .Parts.OfType<TokenPanel>());

        PanelLayout Chart(TokenHistory history) =>
            new(183, [new TokenPanel(new(18, 0, 316, 183), history, filled.Selection)]);
        var current = Chart(filled.History);
        Assert.True(current.CanUpdateInPlace(Chart(initial.History)));
        Assert.False(current.CanUpdateInPlace(Chart(filled.History with { Source = QuotaSource.Codex })));
        Assert.False(current.CanUpdateInPlace(Chart(filled.History with { Metrics = account.History.Metrics })));
        Assert.False(current.CanUpdateInPlace(Chart(filled.History with { Language = "other" })));
        var tomorrow = local.Show(window, Today.AddDays(1));
        Assert.Equal(7, tomorrow.Selection.Index(tomorrow.History));
        Assert.Equal("42", tomorrow.History.Metrics[0].Value);
        Assert.Equal("—", tomorrow.History.Days[^1].Value);
        local.Clear();
        var cleared = local.Show(null, Today);
        Assert.All(cleared.History.Metrics, metric => Assert.Equal("—", metric.Value));
        Assert.Same(initial.Selection, cleared.Selection);
    }
}
