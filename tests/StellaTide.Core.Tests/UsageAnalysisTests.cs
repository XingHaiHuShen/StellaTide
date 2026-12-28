using System.Globalization;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

[Collection("Localization")]
public sealed class UsageAnalysisTests
{
    private static readonly DateOnly Today = new(2027, 1, 2);
    private static readonly UsageTotals Priced =
        TokenSourceProfile.Codex.Analyze(new(105000, 100000, 80000, 0, 5000, 1200), "gpt-6.3-astra");

    private static UsageAnalysisSnapshot Snapshot(params DailyUsageAnalysis[] days) =>
        new(QuotaSource.Codex, UsageAnalysisScope.Local, Today, days);

    [Fact]
    public void TotalsAreAdditiveForKnownFieldsAndCoverageIsPerRequest()
    {
        Assert.Equal(Priced, default(UsageTotals).Add(Priced));
        Assert.Equal(Priced, Priced.Add(default));
        var unknown = TokenSourceProfile.Codex.Analyze(new(400, 300, 80, null, 100, null), null);
        var total = Priced.Add(unknown);
        Assert.Equal(total, unknown.Add(Priced));
        Assert.Equal(new UsageTotals(2, 105400, 100300, 80080, null, 5100, null, 1, 0.392m, 0.608m), total);
        Assert.Null(unknown.CostUsd);
        Assert.Null(unknown.SavingsUsd);
        Assert.Equal(0, unknown.PricedSamples);
        Assert.Equal(0.784m, total.Add(Priced).CostUsd);
    }

    [Fact]
    public void CorruptCountsDoNotCreateFalseHitsOrNegativeInput()
    {
        var bad = TokenSourceProfile.Codex.Analyze(new(40, 12, 8, 5, 28, 29), "gpt-5.4");
        Assert.Null(bad.CachedInput);
        Assert.Null(bad.CacheWriteInput);
        Assert.Null(bad.ReasoningOutput);
        Assert.Equal(12, bad.Input);
        Assert.Equal(28, bad.Output);
        Assert.Null(bad.CostUsd);
        var inconsistent = TokenSourceProfile.Codex.Analyze(new(45, 20, 10, 5, 20, 0), "gpt-5.4");
        Assert.Null(inconsistent.Input);
        Assert.Null(inconsistent.Output);
        Assert.Null(inconsistent.CostUsd);
        Assert.Null(Priced.Add(inconsistent).CachedInput);
        Assert.Equal(default, TokenSourceProfile.Codex.Analyze(new(-1, 0, 0, 0, 0, 0), "gpt-5.4"));
        var huge = TokenSourceProfile.Codex.Analyze(new(long.MaxValue, long.MaxValue, 1, 1, 0, 0), "gpt-5.5");
        var overflow = huge.Add(Priced);
        Assert.Null(overflow.Input);
        Assert.Null(overflow.Total);
        Assert.Null(overflow.CostUsd);
        Assert.Null(overflow.Add(Priced).CostUsd);
    }

    [Fact]
    public void CalendarCountsTodayAndThePrecedingSixOrTwentySevenDaysOnly()
    {
        var other = TokenSourceProfile.Codex.Analyze(new(10_000, 10_000, 0, 0, 0, 0), "unknown");
        var snapshot = Snapshot(new(Today.AddDays(-28), Priced), new(Today.AddDays(-27), other),
            new(Today.AddDays(-7), other), new(Today.AddDays(-6), other),
            new(Today, Priced), new(Today.AddDays(1), Priced));
        UsageAnalysisPresentation Show(UsageAnalysisRange range) =>
            UsageAnalysisPresentation.From(snapshot, range, Today);
        Assert.Equal(0.8, Show(UsageAnalysisRange.Today).HitFraction);
        Assert.Equal(80000d / 110000, Show(UsageAnalysisRange.Last7Days).HitFraction);
        var month = Show(UsageAnalysisRange.Last28Days);
        Assert.Equal(80000d / 130000, month.HitFraction);
        Assert.Equal(Strings.Format("Analysis_Priced", 1, 4), month.Coverage);
        Assert.Equal(8, month.Metrics.Count);
        Assert.Equal(2, month.Metrics.Count(metric => metric.Money));
        var yesterday = snapshot with { ThroughDate = Today.AddDays(-1) };
        var stale = UsageAnalysisPresentation.From(yesterday, UsageAnalysisRange.Today, Today);
        Assert.Null(stale.HitFraction);
        Assert.Equal(Strings.Get("Analysis_Incomplete"), stale.Coverage);
    }

    [Fact]
    public void DatedGapsAffectOnlyRangesThatContainThemAndActiveScansAffectEveryRange()
    {
        var snapshot = Snapshot(new DailyUsageAnalysis(Today, Priced)) with { IsPartial = true };
        var priced = Strings.Format("Analysis_Priced", 1, 1);
        var partial = Strings.Format("Analysis_Partial", priced);
        string Coverage(UsageAnalysisRange range, int? ago) => UsageAnalysisPresentation.From(
            snapshot with { MissingThrough = ago.HasValue ? Today.AddDays(-ago.Value) : null }, range, Today).Coverage;
        Assert.Equal(priced, Coverage(UsageAnalysisRange.Today, 1));
        Assert.Equal(partial, Coverage(UsageAnalysisRange.Last7Days, 1));
        Assert.Equal(priced, Coverage(UsageAnalysisRange.Last7Days, 7));
        Assert.Equal(partial, Coverage(UsageAnalysisRange.Last28Days, 7));
        foreach (var range in Enum.GetValues<UsageAnalysisRange>()) Assert.Equal(partial, Coverage(range, null));
    }

    [Fact]
    public void DesktopPricingDescribesObservableRecordsAndDoesNotInferMissingCounters()
    {
        var total = TokenSourceProfile.Antigravity.Analyze(new(500, 420, 300, null, 80, null), "gemini-4-carbon");
        Assert.Equal(0.00214m, total.CostUsd);
        Assert.Equal(0.00114m, total.SavingsUsd);
        var unpriced = TokenSourceProfile.Antigravity.Analyze(new(210, 200, 20, null, 10, null), "unknown");
        var snapshot = Snapshot(new DailyUsageAnalysis(Today, total.Add(unpriced))) with { Source = QuotaSource.Antigravity };
        var card = UsageAnalysisPresentation.From(snapshot, UsageAnalysisRange.Today, Today, QuotaSource.Antigravity);
        Assert.Equal(320d / 620, card.HitFraction);
        Assert.Equal(Strings.Format("Analysis_AgyPriced", 1, 2), card.Coverage);
        Assert.Equal("—", card.Metrics[3].Value);
        Assert.Equal("—", card.Metrics[5].Value);
    }

    [Fact]
    public void PresentationNeverBorrowsAReadingFromAnotherSourceOrScope()
    {
        var codex = Snapshot(new DailyUsageAnalysis(Today, Priced));
        var agy = codex with { Source = QuotaSource.Antigravity };
        foreach (var source in new[] { QuotaSource.Codex, QuotaSource.Antigravity })
        {
            var wrong = source == QuotaSource.Codex ? agy : codex;
            foreach (var snapshot in new[] { wrong, wrong with { Source = source, Scope = (UsageAnalysisScope)99 }, null })
            {
                var card = UsageAnalysisPresentation.From(snapshot, UsageAnalysisRange.Today, Today, source);
                Assert.Equal(source, card.Source);
                Assert.Null(card.HitFraction);
                Assert.Equal("—", card.HitRate);
                Assert.All(card.Metrics, metric => Assert.Equal("—", metric.Value));
                Assert.Equal(Strings.Get("Analysis_Empty"), card.Coverage);
            }
        }
        var local = UsageAnalysisPresentation.From(agy, UsageAnalysisRange.Today, Today, QuotaSource.Antigravity);
        Assert.Equal(0.8, local.HitFraction);
        Assert.Contains("Antigravity", local.ScopeNote);
        Assert.DoesNotContain("Codex", local.ScopeNote);
    }

    [Fact]
    public void MissingCountersDoNotCreateAZeroRateAndEmptyInputHasNoDenominator()
    {
        var unknown = TokenSourceProfile.Codex.Analyze(new(40, 30, null, null, 10, null), "gpt-5.5");
        var zero = TokenSourceProfile.Codex.Analyze(new(40, 0, 0, 0, 40, 0), "gpt-5.5");
        foreach (var total in new[] { unknown, unknown.Add(Priced), zero })
        {
            var card = UsageAnalysisPresentation.From(
                Snapshot(new DailyUsageAnalysis(Today, total)), UsageAnalysisRange.Today, Today);
            Assert.Null(card.HitFraction);
            Assert.Equal("—", card.HitRate);
            Assert.Equal(total == zero ? "0" : "—", card.Metrics[2].Value);
        }
    }

    [Theory]
    [InlineData("zh-CN", "用量分析", "近 7 天", "已估价 1/1 次请求")]
    [InlineData("en-US", "Usage analysis", "7 days", "Requests priced  1/1")]
    public void LanguageChangesApplyToMetricsAndNotesWithoutLosingTheSelectedWindow(
        string culture, string title, string period, string coverage)
    {
        var prior = Strings.Current.Culture;
        try
        {
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo(culture));
            var range = UsageAnalysisRange.Last7Days;
            var snapshot = Snapshot(new DailyUsageAnalysis(Today, Priced));
            var card = UsageAnalysisPresentation.From(snapshot, range, Today);
            Assert.Equal((range, title, period, coverage), (card.Range, card.Title, card.WeekLabel, card.Coverage));
            Assert.Equal("80%", card.HitRate);
            Assert.Equal(["100,000", "80,000", "20,000", "0", "5,000", "1,200", "$0.392", "$0.608"],
                card.Metrics.Select(row => row.Value));
            Assert.Contains("30", card.Assumptions);
            Assert.All(card.Metrics, row => Assert.DoesNotContain("Analysis_", row.Label));
            var partial = UsageAnalysisPresentation.From(snapshot with { IsPartial = true }, range, Today);
            Assert.Equal(Strings.Format("Analysis_Partial", coverage), partial.Coverage);
            var tiny = TokenSourceProfile.Codex.Analyze(new(2, 1, 0, 1, 1, 0), "gpt-6-luna");
            var small = UsageAnalysisPresentation.From(Snapshot(new DailyUsageAnalysis(Today, tiny)), range, Today);
            Assert.Equal("$0.000000625", small.Metrics[6].Value);
            Assert.Equal("-$0.000000025", small.Metrics[7].Value);
        }
        finally
        {
            Strings.Current.SetCulture(prior);
        }
    }
}
