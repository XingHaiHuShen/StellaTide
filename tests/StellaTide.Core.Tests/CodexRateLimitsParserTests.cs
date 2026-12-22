using System.Text.Json;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Tests;

public sealed class CodexRateLimitsParserTests
{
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
