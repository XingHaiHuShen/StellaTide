using System.Text.Json;
using StellaTide.Diagnostics;
using StellaTide.Domain;

namespace StellaTide.Core.Tests;

public sealed class DiagnosticTests
{
    [Fact]
    public void GeneralNamedQuotaTakesPrecedenceAndOnlyItsCapabilitiesArePublic()
    {
        using var result = JsonDocument.Parse("""
            {
              "accountId": "synthetic-private-id",
              "rateLimits": { "primary": { "usedPercent": 2, "windowDurationMins": 300 } },
              "rateLimitsByLimitId": {
                "codex": { "planType": "synthetic-private-plan",
                  "secondary": { "usedPercent": 37.5, "windowDurationMins": 10080, "resetsAt": 1893456000 } },
                "model": { "primary": { "usedPercent": 2, "windowDurationMins": 1 } }
              }
            }
            """);
        var quota = CodexCheck.Summarize(result.RootElement);
        Assert.Equal(CheckResult.Ready, quota.Result);
        Assert.Equal((false, true, false, true), (quota.FiveHours, quota.Weekly, quota.Other, quota.ResetTime));
        Assert.Equal("synthetic-private-plan", quota.Limits!.PlanType);
        var fields = JsonSerializer.SerializeToElement(quota);
        Assert.Equal(["Result", "FiveHours", "Weekly", "Other", "ResetTime"],
            fields.EnumerateObject().Select(field => field.Name));
        Assert.DoesNotContain("synthetic-private", quota.ToString());
    }

    [Theory]
    [InlineData("""{"rateLimitsByLimitId":{"codex":null}}""", "InvalidReply")]
    [InlineData("""{"rateLimits":{"primary":{"usedPercent":"5"},"secondary":{"usedPercent":0}}}""", "InvalidReply")]
    [InlineData("""{"rateLimitsByLimitId":{"model":{"primary":{"usedPercent":50}}}}""", "NoGeneralQuota")]
    [InlineData("""{"rateLimits":{"primary":null}}""", "NoGeneralQuota")]
    public void NoPartialReadingEscapesAnUnusableResponse(string json, string expected)
    {
        using var result = JsonDocument.Parse(json);
        var quota = CodexCheck.Summarize(result.RootElement);
        Assert.Equal(expected, quota.Result.ToString());
        Assert.Null(quota.Limits);
        Assert.False(quota.FiveHours || quota.Weekly || quota.Other || quota.ResetTime);
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("[]", true)]
    [InlineData("{}", true)]
    [InlineData("""{"usedPercent":null}""", true)]
    [InlineData("""{"usedPercent":"37"}""", true)]
    [InlineData("""{"usedPercent":1e999}""", true)]
    [InlineData("""{"usedPercent":-1}""", true, 0d)]
    [InlineData("""{"usedPercent":101}""", true, 100d)]
    [InlineData("""{"usedPercent":0,"windowDurationMins":null,"resetsAt":null}""", false, 0d)]
    [InlineData("""{"usedPercent":100,"windowDurationMins":300,"resetsAt":1}""", false, 100d)]
    [InlineData("""{"usedPercent":30,"windowDurationMins":0}""", true, 30d)]
    [InlineData("""{"usedPercent":30,"windowDurationMins":-1}""", true, 30d)]
    [InlineData("""{"usedPercent":30,"windowDurationMins":1.5}""", true, 30d)]
    [InlineData("""{"usedPercent":30,"windowDurationMins":"invalid"}""", true, 30d)]
    [InlineData("""{"usedPercent":30,"resetsAt":123.5}""", true, 30d)]
    [InlineData("""{"usedPercent":30,"resetsAt":"invalid"}""", true, 30d)]
    [InlineData("""{"usedPercent":30,"resetsAt":9223372036854775807}""", true, 30d)]
    public void WindowValidityIsSharedButDiagnosticsNeverAdvertisePartialQuota(
        string primary, bool malformed, double? normalized = null)
    {
        var data = JsonElement.Parse($$"""
            {"rateLimits":{"primary":{{primary}},"secondary":{"usedPercent":2,"windowDurationMins":10080} } }
            """);
        var check = CodexCheck.Summarize(data);
        var display = CodexCheck.Summarize(data, keepPartialReading: true);
        Assert.Equal(malformed ? CheckResult.InvalidReply : CheckResult.Ready, check.Result);
        Assert.Equal(check.Result, display.Result);
        Assert.Equal(!malformed, check.Weekly);
        Assert.Equal(!malformed, display.Weekly);
        Assert.Equal(malformed, display.Limits!.HasMalformedWindows);
        var windows = Assert.Single(display.Limits.Limits).Windows;
        Assert.Equal(98, Assert.Single(windows, w => w.WindowDurationMinutes == 10_080).RemainingPercent);
        Assert.Equal(normalized, windows.SingleOrDefault(w => w.WindowDurationMinutes != 10_080)?.UsedPercent);
        if (malformed) Assert.False(check.FiveHours || check.Other || check.ResetTime);
        Assert.Equal(malformed, check.Limits == null);
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("{}", false)]
    [InlineData("[]", true)]
    [InlineData("42", true)]
    public void MalformedNamedMapLeavesLegacyQuotaForDisplayOnly(string named, bool malformed)
    {
        var data = JsonElement.Parse($$"""
            {"accountId":"synthetic","rateLimitsByLimitId":{{named}},
             "rateLimits":{"primary":{"usedPercent":2,"windowDurationMins":10080} },
             "rateLimitResetCredits":{"availableCount":1} }
            """);
        var display = CodexCheck.Summarize(data, keepPartialReading: true);
        Assert.Equal(malformed ? CheckResult.InvalidReply : CheckResult.Ready, display.Result);
        var limits = Assert.IsType<UsageRateLimits>(display.Limits);
        Assert.Equal(98, Assert.Single(Assert.Single(limits.Limits).Windows).RemainingPercent);
        var safe = ResetCreditSelection.For(limits, limits.Limits, DateTimeOffset.UnixEpoch);
        Assert.Equal(malformed, safe.ResetCredits is null);
    }

    [Theory]
    [InlineData("""{"codex":{"primary":{}},"model":{"primary":{"usedPercent":2}}}""")]
    [InlineData("""{"codex":null,"model":[]}""")]
    public void InvalidNamedWindowsNeitherFallBackToLegacyNorSupplyAnUnusableReading(string buckets)
    {
        var data = JsonElement.Parse($$"""
            {"rateLimits":{"primary":{"usedPercent":0} },"rateLimitsByLimitId":{{buckets}} }
            """);
        var rejected = CodexCheck.Summarize(data, keepPartialReading: true);
        Assert.Equal(CheckResult.InvalidReply, rejected.Result);
        Assert.Null(rejected.Limits);

        var legacy = JsonElement.Parse("""
            {"rateLimits":{"primary":{}},"rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":0}}}}
            """);
        Assert.Equal(CheckResult.Ready, CodexCheck.Summarize(legacy).Result);
        var empty = JsonElement.Parse("""
            {"rateLimits":{"primary":{"usedPercent":0}},"rateLimitsByLimitId":{}}
            """);
        Assert.Equal(CheckResult.Ready, CodexCheck.Summarize(empty).Result);
    }

    [Theory]
    [InlineData("401: synthetic-private-id", "SignIn")]
    [InlineData("429: synthetic-private-id", "Throttled")]
    [InlineData("-32601: synthetic-private-id", "Unsupported")]
    [InlineData("-326010: synthetic-private-id", "Rejected")]
    [InlineData("-1: network failure at hostname:4016 id=14297", "Network")]
    public void NumericCodesAreMatchedOnlyInTheRpcCodePosition(string message, string expected)
    {
        var error = new InvalidOperationException("Codex app-server error " + message);
        Assert.Equal(expected, CodexCheck.Classify(error).ToString());
    }

    [Fact]
    public void TransportFailuresAreReportedWithoutTheExceptionText()
    {
        const string marker = "synthetic-private-id";
        Assert.Equal(CheckResult.TimedOut, CodexCheck.Classify(new OperationCanceledException(marker)));
        Assert.Equal(CheckResult.TimedOut, CodexCheck.Classify(new TimeoutException(marker)));
        Assert.Equal(CheckResult.Disconnected, CodexCheck.Classify(new IOException(marker)));
        Assert.Equal(CheckResult.InvalidReply, CodexCheck.Classify(new JsonException(marker)));
    }
}
