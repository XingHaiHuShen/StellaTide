using System.Text.Json;
using StellaTide.Diagnostics;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Tests;

public sealed class CodexRateLimitsParserTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DuplicateGeneralBucketsExposeOnlyAgreedWindowsForDisplay(bool aliasFirst)
    {
        const string first = """
            "codex":{"planType":"plus","primary":{"usedPercent":0,"windowDurationMins":300},
                "secondary":{"usedPercent":15,"windowDurationMins":10080,"resetsAt":120}}
            """;
        const string alias = """
            "alias":{"limitId":"CODEX","planType":"pro","primary":{"usedPercent":15,"windowDurationMins":10080,"resetsAt":120},
                "secondary":{"usedPercent":65,"windowDurationMins":300}}
            """;
        var pair = aliasFirst ? alias + "," + first : first + "," + alias;
        var data = JsonElement.Parse($$"""
            {"accountId":"example","rateLimitsByLimitId":{ {{pair}},
                "model":{"primary":{"usedPercent":92,"windowDurationMins":300} } },
             "rateLimitResetCredits":{"availableCount":1} }
            """);
        var check = CodexCheck.Summarize(data);
        Assert.Equal(CheckResult.InvalidReply, check.Result);
        Assert.Null(check.Limits);
        var display = CodexCheck.Summarize(data, keepPartialReading: true);
        var limits = Assert.IsType<UsageRateLimits>(display.Limits);
        Assert.True(limits.HasMalformedWindows);
        Assert.Null(limits.PlanType);
        var general = Assert.Single(limits.Limits, bucket => bucket.IsGeneral);
        var agreed = Assert.Single(general.Windows);
        Assert.Equal(10_080, agreed.WindowDurationMinutes);
        Assert.Equal(15, agreed.UsedPercent);
        Assert.Equal(92, Assert.Single(Assert.Single(limits.Limits, bucket => !bucket.IsGeneral).Windows).UsedPercent);
        var safe = ResetCreditSelection.For(limits, limits.Limits, DateTimeOffset.UnixEpoch);
        Assert.Null(safe.ResetCredits);
        Assert.Empty(safe.Limits);
    }

    [Theory]
    [InlineData(300, 20, 20, 120, 1)]
    [InlineData(300, 20, 20, 130, 0)]
    [InlineData(300, 20, 21, 120, 0)]
    [InlineData(300, 101, 102, 120, 0)]
    [InlineData(null, 20, 20, 120, 0)]
    [InlineData(10_080, 20, 20, 120, 0)]
    public void RepeatedGeneralBucketsCannotCombineIndependentPeriodsOrOverrideAConflict(
        int? duration, int firstUsed, int used, int deadline, int visible)
    {
        var original = new
        {
            limitId = "codex",
            primary = new { usedPercent = firstUsed, windowDurationMins = duration.HasValue ? 300 : (int?)null, resetsAt = 120 }
        };
        var other = original with
        {
            primary = new { usedPercent = used, windowDurationMins = duration, resetsAt = deadline }
        };
        var data = JsonSerializer.SerializeToElement(new
        {
            rateLimitsByLimitId = new { codex = original, other, copy = original },
            rateLimits = original
        });
        var limits = CodexRateLimitsParser.Parse(data);
        Assert.True(limits.HasMalformedWindows);
        Assert.Equal(visible, Assert.Single(limits.Limits).Windows.Count);
        Assert.Equal(CheckResult.InvalidReply, CodexCheck.Summarize(data).Result);
    }

    [Theory]
    [InlineData(300, 20, 120, true, 1)]
    [InlineData(300, 20, 130, true, 0)]
    [InlineData(300, 21, 120, true, 0)]
    [InlineData(10_080, 21, 120, false, 2)]
    [InlineData(null, 21, 120, false, 2)]
    public void ARepeatedExplicitPeriodInOneBucketIsAmbiguousButDistinctWindowsAreValid(
        int? duration, int used, int deadline, bool malformed, int visible)
    {
        var data = JsonSerializer.SerializeToElement(new
        {
            rateLimits = new
            {
                primary = new { usedPercent = 20, windowDurationMins = duration.HasValue ? 300 : (int?)null, resetsAt = 120 },
                secondary = new { usedPercent = used, windowDurationMins = duration, resetsAt = deadline }
            }
        });
        var limits = CodexRateLimitsParser.Parse(data);
        Assert.Equal(malformed, limits.HasMalformedWindows);
        Assert.Equal(visible, Assert.Single(limits.Limits).Windows.Count);
        Assert.Equal(malformed ? CheckResult.InvalidReply : CheckResult.Ready, CodexCheck.Summarize(data).Result);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("null", true)]
    public void OneGeneralAliasCanReportOnlyAWeeklyLimit(string model, bool malformed)
    {
        var data = JsonElement.Parse($$"""
            {"accountId":"example","rateLimitsByLimitId":{
                "alias":{"limitId":"codex","secondary":{"usedPercent":12,"windowDurationMins":10080} },
                "model":{{model}} }, "rateLimitResetCredits":{"availableCount":1} }
            """);
        var limits = CodexRateLimitsParser.Parse(data);
        Assert.Equal(malformed, limits.HasMalformedWindows);
        Assert.Equal(10_080, Assert.Single(new UsageSnapshot(limits, DateTimeOffset.UnixEpoch).GeneralWindows).WindowDurationMinutes);
        var safe = ResetCreditSelection.For(limits, limits.Limits, DateTimeOffset.UnixEpoch);
        Assert.Equal(malformed, safe.ResetCredits is null);
    }

    [Fact]
    public void UsesOnlyTheRootAccountFingerprintAndExplicitCreditType()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "accountId": "example-account",
              "rateLimits": { "primary": { "usedPercent": 15, "resetsAt": null } },
              "rateLimitResetCredits": {
                "availableCount": 5,
                "credits": [
                  { "id": "typed", "status": "available", "grantedAt": 10, "expiresAt": 90, "resetType": "codexRateLimits" },
                  { "id": "unknown", "status": "available", "grantedAt": 10, "expiresAt": 90, "resetType": "unknown" },
                  { "id": "missing", "status": "available", "grantedAt": 10, "expiresAt": null },
                  { "id": " ", "status": "available", "grantedAt": 10, "expiresAt": 90 },
                  null
                ]
              }
            }
            """);

        var result = CodexRateLimitsParser.Parse(document.RootElement);

        Assert.Matches("^[0-9A-F]{64}$", result.AccountKey);
        Assert.Equal(result.AccountKey, CodexRateLimitsParser.Parse(document.RootElement).AccountKey);
        Assert.NotEqual(result.AccountKey,
            CodexRateLimitsParser.Parse(JsonSerializer.SerializeToElement(new { accountId = "other" })).AccountKey);
        Assert.Null(CodexRateLimitsParser.Parse(
            JsonSerializer.SerializeToElement(new { rateLimits = new { accountId = "nested" } })).AccountKey);
        Assert.Null(CodexRateLimitsParser.Parse(JsonSerializer.SerializeToElement(new { accountId = "  " })).AccountKey);
        Assert.Collection(result.ResetCredits!.Credits!,
            typed => Assert.True(typed.IsCodexRateLimitReset),
            unknown => Assert.False(unknown.IsCodexRateLimitReset),
            missing =>
            {
                Assert.False(missing.IsCodexRateLimitReset);
                Assert.Null(missing.ExpiresAt);
            });
    }

    [Fact]
    public void ParseSeparatesGeneralAndModelSpecificLimits()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "rateLimitsByLimitId": {
                "codex": {
                  "limitId": "codex",
                  "planType": "pro",
                  "primary": {
                    "usedPercent": 25,
                    "windowDurationMins": 10080,
                    "resetsAt": 1893456000
                  }
                },
                "codex_bengalfox": {
                  "limitId": "codex_bengalfox",
                  "limitName": "GPT-5.3-Codex-Spark",
                  "primary": {
                    "usedPercent": 90,
                    "windowDurationMins": 300
                  }
                }
              }
            }
            """);

        var result = CodexRateLimitsParser.Parse(document.RootElement);

        Assert.Equal("pro", result.PlanType);
        Assert.Collection(
            result.Limits,
            general =>
            {
                Assert.True(general.IsGeneral);
                Assert.Equal("Codex", general.Label);
                var window = Assert.Single(general.Windows);
                Assert.Equal("Weekly limit", window.Label);
                Assert.Equal(75, window.RemainingPercent);
            },
            modelSpecific =>
            {
                Assert.False(modelSpecific.IsGeneral);
                Assert.Equal("GPT-5.3-Codex-Spark", modelSpecific.Label);
                Assert.Equal(10, Assert.Single(modelSpecific.Windows).RemainingPercent);
            });
    }

    [Fact]
    public void ParseReadsCreditsSpendControlAndResetCredits()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "rateLimitsByLimitId": {
                "codex": {
                  "limitId": "codex",
                  "primary": { "usedPercent": 20, "windowDurationMins": 300 },
                  "credits": { "hasCredits": true, "unlimited": false, "balance": "12.5" },
                  "individualLimit": {
                    "used": "5",
                    "limit": "20",
                    "remainingPercent": 75,
                    "resetsAt": 1893456000
                  },
                  "spendControlReached": false
                }
              },
              "rateLimitResetCredits": {
                "availableCount": 2,
                "credits": [{
                  "id": "reset-1",
                  "status": "available",
                  "grantedAt": 1893450000,
                  "expiresAt": 1893456000,
                  "title": "Rate-limit reset"
                }]
              }
            }
            """);

        var result = CodexRateLimitsParser.Parse(document.RootElement);

        var limit = Assert.Single(result.Limits);
        Assert.Equal("12.5", Assert.IsType<StellaTide.Domain.CreditBalance>(limit.Credits).Balance);
        Assert.Equal(75, Assert.IsType<StellaTide.Domain.SpendLimit>(limit.IndividualLimit).RemainingPercent);
        Assert.False(limit.SpendControlReached);
        var resetSummary = Assert.IsType<StellaTide.Domain.ResetCreditSummary>(result.ResetCredits);
        Assert.Equal(2, resetSummary.AvailableCount);
        Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<StellaTide.Domain.RateLimitResetCredit>>(
            resetSummary.Credits));
    }

    [Fact]
    public void ParseSupportsLegacyShapeAndClampsPercentages()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "rateLimits": {
                "limitId": "codex",
                "primary": { "usedPercent": 125, "windowDurationMins": 300 },
                "secondary": { "usedPercent": -10, "windowDurationMins": 10080 }
              }
            }
            """);

        var result = CodexRateLimitsParser.Parse(document.RootElement);

        var windows = Assert.Single(result.Limits).Windows;
        Assert.Equal(2, windows.Count);
        Assert.Equal(100, windows[0].UsedPercent);
        Assert.Equal(0, windows[0].RemainingPercent);
        Assert.Equal(0, windows[1].UsedPercent);
        Assert.Equal(100, windows[1].RemainingPercent);
    }
}
