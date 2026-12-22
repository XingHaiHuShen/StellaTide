using System.Text.Json;
using StellaTide.Diagnostics;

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
