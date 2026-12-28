using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Tests;

public sealed class TokenSourceProfileTests
{
    private static readonly DateOnly Today = new(2026, 12, 28);
    private static readonly TokenModules Both = new(true, true);
    private static readonly TokenActivitySummary Account = new(9_999, 500, 30, 9, 21, [new(Today, 0)]);
    private static readonly LocalTokenReading Desktop = new(QuotaSource.Antigravity,
        [new(Today.AddDays(-28), 900), new(Today.AddDays(-27), 70), new(Today.AddDays(-3), 0),
         new(Today.AddDays(-2), -1), new(Today, 30), new(Today, 45), new(Today.AddDays(1), 800)],
        new(QuotaSource.Antigravity, UsageAnalysisScope.Local, Today, []));

    [Fact]
    public void LocalHistoryUsesOnlyVisibleCalendarDaysAndCannotAcquireAccountMetrics()
    {
        var source = TokenSourceProfile.For(QuotaSource.Antigravity);
        var reading = source.Project(Both, Desktop, Today, Account);
        var chart = Assert.IsType<TokenActivitySummary>(reading.Activity);
        Assert.Equal(new TokenWindowMetrics(115, 70, 2), chart.WindowMetrics);
        Assert.Equal([70L, 0, 45], chart.DailyUsage.Select(day => day.Tokens));
        Assert.All(chart.DailyUsage, day => Assert.Equal(TokenUsageSource.Local, day.Source));
        Assert.Null(chart.LifetimeTokens);
        Assert.Null(chart.LongestRunningTurnSeconds);
        Assert.Null(chart.CurrentStreakDays);
        Assert.Same(Desktop.Analysis, reading.Analysis);

        var none = source.Project(Both, Desktop with { Daily = [] }, Today);
        Assert.Equal(new TokenWindowMetrics(null, null, null), none.Activity?.WindowMetrics);
        var zero = source.Project(Both, Desktop with { Daily = [new(Today, 0)] }, Today);
        Assert.Equal(new TokenWindowMetrics(0, 0, 0), zero.Activity?.WindowMetrics);
        var large = source.Project(Both, Desktop with { Daily = [new(Today, long.MaxValue), new(Today.AddDays(-1), 1)] }, Today);
        Assert.Equal(new TokenWindowMetrics(null, long.MaxValue, 2), large.Activity?.WindowMetrics);
    }

    [Fact]
    public void EachSourceHasAnExplicitHistoryModeAndRejectsWronglyWiredReadersIncludingChartOnly()
    {
        var chartOnly = new TokenModules(true, false);
        foreach (var id in Enum.GetValues<QuotaSource>()) Assert.Equal(id, TokenSourceProfile.For(id).Id);
        Assert.Throws<ArgumentOutOfRangeException>(() => TokenSourceProfile.For((QuotaSource)999));
        var desktop = TokenSourceProfile.For(QuotaSource.Antigravity);
        var codex = TokenSourceProfile.For(QuotaSource.Codex);
        var wrong = Desktop with { Source = QuotaSource.Codex };
        Assert.Null(codex.Project(chartOnly, Desktop with { Analysis = null }, Today).Activity);
        Assert.Null(codex.Project(Both, wrong, Today).Analysis);
        Assert.Null(desktop.Project(chartOnly, wrong with { Analysis = null }, Today).Activity);
        var chart = desktop.Project(chartOnly, Desktop, Today);
        Assert.NotNull(chart.Activity);
        Assert.Null(chart.Analysis);
        Assert.Null(chart.For(QuotaSource.Codex).Activity);
        var analysis = desktop.Project(new(false, true), Desktop, Today);
        Assert.Null(analysis.Activity);
        Assert.NotNull(analysis.Analysis);
        Assert.Null(analysis.For(QuotaSource.Codex).Analysis);
        var account = codex.Project(Both, wrong with { Analysis = null }, Today, Account);
        Assert.Equal(0, account.Activity!.DailyUsage[^1].Tokens);
        Assert.Equal(Account.LifetimeTokens, account.Activity.LifetimeTokens);
        Assert.Null(account.Activity.WindowMetrics);
        Assert.Null(account.For(QuotaSource.Antigravity).Activity);
    }

    [Fact]
    public void AReaderWithoutAPriceTableStillComputesCountsAndNeverBorrowsAnotherPrice()
    {
        var sample = new UsageBreakdown(500, 420, 300, 0, 80, null);
        var unpriced = TokenSourceProfile.Antigravity with { Estimate = null };
        var totals = unpriced.Analyze(sample, "gemini-4-carbon");
        Assert.Equal(500, totals.Total);
        Assert.Equal(300, totals.CachedInput);
        Assert.Null(totals.CostUsd);
        Assert.Equal(0, totals.PricedSamples);
        Assert.Equal(totals, TokenSourceProfile.Codex.Analyze(sample, "gemini-4-carbon"));
        Assert.Equal(totals, TokenSourceProfile.Antigravity.Analyze(sample, "gpt-6.3-astra"));
        Assert.NotNull(TokenSourceProfile.Antigravity.Analyze(sample, "gemini-4-carbon").CostUsd);
        Assert.NotNull(TokenSourceProfile.Codex.Analyze(sample, "gpt-6.3-astra").CostUsd);
    }

    [Fact]
    public void RebuiltArraysDoNotTriggerARedrawButCoverageCalendarAndSourceChangesDo()
    {
        var source = TokenSourceProfile.For(QuotaSource.Antigravity);
        var first = source.Project(Both, Desktop, Today);
        var copy = source.Project(Both, Desktop with { Daily = Desktop.Daily.ToArray(),
            Analysis = Desktop.Analysis! with { Days = Desktop.Analysis!.Days.ToList() } }, Today);
        Assert.True(first.HasSameData(copy));
        Assert.False(first.HasSameData(copy with { Source = QuotaSource.Codex }));
        Assert.False(first.HasSameData(copy with { Analysis = copy.Analysis! with { IsPartial = true } }));
        Assert.False(first.HasSameData(source.Project(Both, Desktop, Today.AddDays(1))));
        Assert.False(first.HasSameData(source.Project(Both, Desktop with { Daily = [] }, Today)));
    }
}
