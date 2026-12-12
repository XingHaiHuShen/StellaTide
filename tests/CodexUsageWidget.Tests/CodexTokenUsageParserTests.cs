using System.Text.Json;
using CodexUsageWidget.Domain;
using CodexUsageWidget.Infrastructure.Codex;

namespace CodexUsageWidget.Tests;

public sealed class CodexTokenUsageParserTests
{
    [Fact]
    public void ParseReadsSummaryAndOrdersValidDailyBuckets()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "summary": {
                "lifetimeTokens": 1234567,
                "peakDailyTokens": 45678,
                "longestRunningTurnSec": 540,
                "currentStreakDays": 8,
                "longestStreakDays": 14
              },
              "dailyUsageBuckets": [
                { "startDate": "2026-06-19", "tokens": 200 },
                { "startDate": "invalid", "tokens": 999 },
                { "startDate": "2026-06-18", "tokens": 100 }
              ]
            }
            """);

        var result = Assert.IsType<TokenActivitySummary>(CodexTokenUsageParser.Parse(document.RootElement));

        Assert.Equal(1_234_567, result.LifetimeTokens);
        Assert.Equal(new DateOnly(2026, 6, 18), result.DailyUsage[0].Date);
        Assert.Equal(new DateOnly(2026, 6, 19), result.DailyUsage[1].Date);
    }

    [Fact]
    public void ParseKeepsValidMetricsAndDaysWhenOtherFieldsAreNullOrInvalid()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "summary": {
                "lifetimeTokens": 900,
                "peakDailyTokens": null,
                "longestRunningTurnSec": "unexpected",
                "currentStreakDays": 0,
                "longestStreakDays": 9223372036854775808
              },
              "dailyUsageBuckets": [
                null,
                { "startDate": "2026-06-19", "tokens": 200 },
                { "startDate": "2026-06-17", "tokens": null },
                { "startDate": "2026-06-16", "tokens": -1 },
                { "startDate": "2026-06-18", "tokens": 0 },
                { "startDate": "2026-06-19", "tokens": 300 }
              ]
            }
            """);

        var result = Assert.IsType<TokenActivitySummary>(CodexTokenUsageParser.Parse(document.RootElement));

        Assert.Equal(900, result.LifetimeTokens);
        Assert.Null(result.PeakDailyTokens);
        Assert.Null(result.LongestRunningTurnSeconds);
        Assert.Equal(0, result.CurrentStreakDays);
        Assert.Null(result.LongestStreakDays);
        Assert.Collection(
            result.DailyUsage,
            day => Assert.Equal(new DailyTokenUsage(new DateOnly(2026, 6, 18), 0), day),
            day => Assert.Equal(new DailyTokenUsage(new DateOnly(2026, 6, 19), 300), day));
    }

    [Theory]
    [InlineData("""{ "summary": null, "dailyUsageBuckets": [{ "startDate": "2026-06-19", "tokens": 12 }] }""")]
    [InlineData("""{ "dailyUsageBuckets": [{ "startDate": "2026-06-19", "tokens": 12 }] }""")]
    public void ParseKeepsDailyBucketsWithoutSummary(string json)
    {
        using var document = JsonDocument.Parse(json);
        var result = Assert.IsType<TokenActivitySummary>(CodexTokenUsageParser.Parse(document.RootElement));

        Assert.Null(result.LifetimeTokens);
        Assert.Equal(new DailyTokenUsage(new DateOnly(2026, 6, 19), 12), Assert.Single(result.DailyUsage));
    }

    [Theory]
    [InlineData("""{ "summary": {}, "dailyUsageBuckets": null }""")]
    [InlineData("null")]
    [InlineData("[]")]
    public void ParseReturnsNullWhenNoActivityMetricsAreAvailable(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Null(CodexTokenUsageParser.Parse(document.RootElement));
    }
}
