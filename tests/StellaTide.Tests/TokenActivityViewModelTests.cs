using System.Globalization;
using StellaTide.Domain;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

[Collection("Localization")]
public sealed class TokenActivityViewModelTests
{
    [Fact]
    public void DailyBarsExposeStyledTooltipContentRelativeToVisiblePeak()
    {
        var date = new DateOnly(2026, 8, 11);
        var activity = new TokenActivitySummary(
            LifetimeTokens: null,
            PeakDailyTokens: null,
            LongestRunningTurnSeconds: null,
            CurrentStreakDays: null,
            LongestStreakDays: null,
            DailyUsage:
            [
                new DailyTokenUsage(date, 50_000),
                new DailyTokenUsage(date.AddDays(1), 100_000)
            ]);

        var viewModel = new TokenActivityViewModel(activity);

        var bar = viewModel.DailyBars[^2];
        Assert.Equal(date.ToString("dddd, MMMM d", CultureInfo.CurrentCulture), bar.DateText);
        Assert.Equal($"{50_000.ToString("N0", CultureInfo.CurrentCulture)} tokens", bar.TokensText);
        Assert.Equal("50% of chart peak", bar.PeakComparisonText);
    }

    [Fact]
    public void CalendarWindowDistinguishesMissingDaysFromKnownZeroAndKeepsUsageSources()
    {
        var endDate = new DateOnly(2026, 8, 31);
        var activity = new TokenActivitySummary(
            LifetimeTokens: null,
            PeakDailyTokens: null,
            LongestRunningTurnSeconds: null,
            CurrentStreakDays: null,
            LongestStreakDays: null,
            DailyUsage:
            [
                new DailyTokenUsage(endDate.AddDays(-28), 30_000),
                new DailyTokenUsage(endDate.AddDays(-27), 0),
                new DailyTokenUsage(endDate.AddDays(-1), 50) { Source = TokenUsageSource.Local },
                new DailyTokenUsage(endDate.AddDays(1), 30_000)
            ])
        {
            WindowEndDate = endDate
        };

        var viewModel = new TokenActivityViewModel(activity);

        Assert.True(viewModel.HasDailyUsage);
        Assert.Equal("Not quota consumption", viewModel.ScopeText);
        Assert.Equal(28, viewModel.DailyBars.Count);
        Assert.True(viewModel.DailyBars[0].HasUsage);
        Assert.Equal("0 tokens", viewModel.DailyBars[0].TokensText);
        Assert.Equal("Account statistics", viewModel.DailyBars[0].SourceText);

        var local = viewModel.DailyBars[^2];
        Assert.Equal(endDate.AddDays(-1).ToString("dddd, MMMM d", CultureInfo.CurrentCulture), local.DateText);
        Assert.Equal("Local statistics", local.SourceText);
        Assert.Equal(44d, local.Height);

        var missing = viewModel.DailyBars[^1];
        Assert.Equal(endDate.ToString("dddd, MMMM d", CultureInfo.CurrentCulture), missing.DateText);
        Assert.False(missing.HasUsage);
        Assert.Equal("No data", missing.TokensText);
        Assert.Null(missing.SourceText);
        Assert.Null(missing.PeakComparisonText);
    }

    [Fact]
    public void DeferredFormattingIgnoresInvalidDurationsAndReusesTheVisibleData()
    {
        var activity = new TokenActivitySummary(100, null, long.MaxValue, null, null,
            [new DailyTokenUsage(new DateOnly(2026, 12, 13), 100)]);
        var model = new TokenActivityViewModel(activity);
        Assert.Equal("100", Assert.Single(model.Metrics).Value);
        Assert.Same(model.Metrics, model.Metrics);
        Assert.Same(model.DailyBars, model.DailyBars);
    }

    [Fact]
    public void EmptySummaryWithoutCalendarAnchorHasNoBars()
    {
        var activity = new TokenActivitySummary(
            LifetimeTokens: null,
            PeakDailyTokens: null,
            LongestRunningTurnSeconds: null,
            CurrentStreakDays: null,
            LongestStreakDays: null,
            DailyUsage: []);

        var viewModel = new TokenActivityViewModel(activity);

        Assert.False(viewModel.HasDailyUsage);
        Assert.Empty(viewModel.DailyBars);
    }
}
