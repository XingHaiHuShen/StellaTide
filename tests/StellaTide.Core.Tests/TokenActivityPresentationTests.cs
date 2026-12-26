using System.Globalization;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

[Collection("Localization")]
public sealed class TokenActivityPresentationTests
{
    [Fact]
    public void CalendarAlignsTheLastFourWeeksAndScalesOnlyVisibleFinalValues()
    {
        var end = new DateOnly(2026, 1, 3);
        var local = new DailyTokenUsage(end.AddDays(-1), 115) { Source = TokenUsageSource.Local };
        var days = TokenActivityPresentation.Calendar(
            [
                new(end.AddDays(-28), 400),
                new(end.AddDays(-27), 0),
                new(end.AddDays(1), 500),
                new(end.AddDays(-1), 600),
                new(end, 200),
                local
            ], end, out var maximum);

        Assert.Equal(28, days.Length);
        Assert.Equal(end.AddDays(-27), days[0].Date);
        Assert.Equal(0, days[0].Usage?.Tokens);
        Assert.Equal(0d, days[0].Fraction);
        Assert.Null(days[1].Usage);
        Assert.Equal(0d, days[1].Fraction);
        Assert.Same(local, days[^2].Usage);
        Assert.Equal(0.575d, days[^2].Fraction);
        Assert.Equal(end, days[^1].Date);
        Assert.Equal(1d, days[^1].Fraction);
        Assert.Equal(200, maximum);
    }

    [Fact]
    public void CalendarClampsToFirstRepresentableDateAndKeepsEmptySlotsAtZero()
    {
        var end = DateOnly.MinValue.AddDays(2);
        var days = TokenActivityPresentation.Calendar([new(end, 0)], end, out _);
        Assert.Equal(3, days.Length);
        Assert.Equal(DateOnly.MinValue, days[0].Date);
        Assert.All(days, day => Assert.Equal(0d, day.Fraction));
        Assert.Null(Assert.Single(TokenActivityPresentation.Calendar([], DateOnly.MinValue, out _)).Usage);
    }

    [Fact]
    public void MissingValuesKeepTheirPositionsWhileZeroIsFormatted()
    {
        var empty = TokenActivityPresentation.Metrics(null);
        Assert.Equal(5, empty.Length);
        Assert.All(empty, item => Assert.Null(item.Value));

        var partial = TokenActivityPresentation.Metrics(new(null, 0, long.MaxValue, null, null, []));
        Assert.Equal(empty.Select(item => item.Label), partial.Select(item => item.Label));
        Assert.Equal([null, "0", null, null, null], partial.Select(item => item.Value));
    }

    [Fact]
    public void MetricsUseTheSelectedAppCultureInBothLanguages()
    {
        var original = Strings.Current.Culture;
        var summary = new TokenActivitySummary(1_234_567, 25_000, 7_380, 2, 11, []);
        try
        {
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo("en-US"));
            var english = TokenActivityPresentation.Metrics(summary);
            Assert.Equal(["Lifetime tokens", "Peak daily tokens", "Longest turn", "Current streak", "Longest streak"],
                english.Select(item => item.Label));
            Assert.Equal(["1,234,567", "25,000", "2h 3m", "2 days", "11 days"], english.Select(item => item.Value));

            Strings.Current.SetCulture(CultureInfo.GetCultureInfo("zh-CN"));
            var chinese = TokenActivityPresentation.Metrics(summary);
            Assert.Equal(["累计 Token", "单日 Token 峰值", "最长任务时长", "当前连续天数", "最长连续天数"],
                chinese.Select(item => item.Label));
            Assert.Equal(["1,234,567", "25,000", "2 小时 3 分钟", "2 天", "11 天"], chinese.Select(item => item.Value));
        }
        finally
        {
            Strings.Current.SetCulture(original);
        }
    }

    [Theory]
    [InlineData(-1L, null)]
    [InlineData(0L, "1m")]
    [InlineData(61L, "2m")]
    [InlineData(3600L, "1h 0m")]
    public void DurationRetainsTheWindowsMinuteAndHourBoundaries(long seconds, string? expected)
    {
        var metrics = TokenActivityPresentation.Metrics(new(null, null, seconds, null, null, []));
        Assert.Equal(expected, metrics[2].Value);
    }
}
