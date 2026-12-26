using System.Text.Json;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Core.Tests;

public sealed class CreditDetailsTests
{
    private static readonly DateTimeOffset Now = new(2029, 12, 31, 23, 55, 0, TimeSpan.Zero);
    private static readonly UsageLimitBucket General = new("codex", "Codex", true,
        [new("5h limit", 23, 300, null)], null, null, null, null);

    private static RateLimitResetCredit Card(string id, int? expiresIn) =>
        new(id, "available", Now.AddDays(-1), expiresIn is { } minutes ? Now.AddMinutes(minutes) : null,
            "private title", "private description");

    private static CreditDetails? Project(UsageLimitBucket general, ResetCreditSummary? resets = null) =>
        CreditDetails.From(new([general], "pro", resets), Now);

    [Fact]
    public void MissingFieldsDifferFromExplicitZerosAndTheServerOwnsThePercentage()
    {
        Assert.Null(Project(General));
        var zero = General with
        {
            Credits = new(false, false, "0"),
            IndividualLimit = new("0", "0", 37, Now.AddHours(1))
        };
        var details = Assert.IsType<CreditDetails>(Project(zero, new(0, [Card("unexpected", 10)])));
        Assert.Equal(zero.Credits, details.Balance);
        Assert.Equal(zero.IndividualLimit, details.Spending);
        Assert.Equal(0, details.Resets!.Count);
        Assert.Empty(details.Resets.Expirations);
        Assert.Empty(details.Models);
    }

    [Theory]
    [InlineData(true, true, "120", null)]
    [InlineData(false, false, null, null)]
    [InlineData(true, false, " ", null)]
    [InlineData(true, false, " 14.00 USD ", "14.00 USD")]
    public void BalancesPreserveUnitsAndAvailability(bool available, bool unlimited, string? text, string? expected)
    {
        var details = Project(General with { Credits = new(available, unlimited, text) });
        Assert.Equal(new CreditBalance(available, unlimited, expected), details!.Balance);
    }

    [Fact]
    public void UnsafeAmountsNeverBecomeTruncatedNumbersAndUnsafeNamesKeepTheirWindows()
    {
        foreach (var value in new[] { new string('9', 4000), "12\u0000", "3\n4", "9\u202e1", "3\u2028", "2\ud800" })
        {
            var account = General with
            {
                Credits = new(true, false, value),
                IndividualLimit = new("1", value, 34, Now)
            };
            var model = new UsageLimitBucket("internal", value, false, General.Windows, null, null, null, null);
            var details = Assert.IsType<CreditDetails>(CreditDetails.From(new([account, model], null, null), Now));
            Assert.Equal(new CreditBalance(true, false, null), details.Balance);
            Assert.Null(details.Spending);
            Assert.Equal(string.Empty, Assert.Single(details.Models).Name);
        }
        Assert.Null(Project(General with { IndividualLimit = new("1", "3", double.NaN, Now) }));
    }

    [Fact]
    public void OnlyNamedModelsExposeLabelsAndEveryValidWindowHasItsOwnEntry()
    {
        using var document = JsonDocument.Parse("""
            { "rateLimitsByLimitId": {
                "codex": { "primary": { "usedPercent": 12 } },
                "private_bucket": { "limitName": "  ", "primary": { "usedPercent": 10 },
                    "credits": { "hasCredits": true, "unlimited": false, "balance": "private" } },
                "internal": { "limitName": "Example 3",
                    "primary": { "windowDurationMins": 10080, "usedPercent": 12 },
                    "secondary": { "windowDurationMins": 300, "usedPercent": 100 } }
            }}
            """);
        var limits = CodexRateLimitsParser.Parse(document.RootElement);
        var unnamed = limits.Limits.Single(bucket => bucket.LimitId == "private_bucket");
        Assert.True(unnamed.UsesFallbackLabel);
        Assert.Equal("Private Bucket", unnamed.Label);
        var details = Assert.IsType<CreditDetails>(CreditDetails.From(limits, Now));
        Assert.Null(details.Balance);
        Assert.Collection(details.Models,
            five =>
            {
                Assert.Equal("Example 3", five.Name);
                Assert.Equal(300, five.Window.WindowDurationMinutes);
                Assert.Equal(0, five.Window.RemainingPercent);
                Assert.Null(five.Window.ResetsAt);
            },
            week => Assert.Equal(10_080, week.Window.WindowDurationMinutes),
            unknown => Assert.Equal(string.Empty, unknown.Name));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(details), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NormalizedOutOfRangeValuesDoNotInventValidReadOnlyDetails()
    {
        using var document = JsonDocument.Parse("""
            { "rateLimitsByLimitId": {
                "codex": { "primary": { "usedPercent": 12 },
                    "individualLimit": { "used":"6", "limit":"10", "remainingPercent":110, "resetsAt":2000000000 } },
                "model": { "primary": { "usedPercent": -10 }, "secondary": { "usedPercent": 115 } }
            }, "rateLimitResetCredits": { "availableCount": -1 } }
            """);
        var limits = CodexRateLimitsParser.Parse(document.RootElement);
        Assert.Equal(0, limits.ResetCredits!.AvailableCount);
        Assert.Equal(100, limits.Limits[0].IndividualLimit!.RemainingPercent);
        Assert.Equal([0d, 100d], limits.Limits[1].Windows.Select(window => window.UsedPercent));
        Assert.Null(CreditDetails.From(limits, Now));
    }

    [Fact]
    public void AConflictingMalformedEntryCannotCertifyADate()
    {
        using var document = JsonDocument.Parse("""
            { "rateLimits": { "primary": { "usedPercent": 12 } },
              "rateLimitResetCredits": { "availableCount": 1, "credits": [
                { "id": "example", "status": "available", "grantedAt": 1, "expiresAt": 2000000000 },
                { "id": "example", "status": "used" }
              ] } }
            """);
        var limits = CodexRateLimitsParser.Parse(document.RootElement);
        Assert.Single(limits.ResetCredits!.Credits!);
        var resets = CreditDetails.From(limits, Now)!.Resets!;
        Assert.Equal(1, resets.Count);
        Assert.Empty(resets.Expirations);
    }

    [Fact]
    public void ExplicitNullMeansNoExpiryWhileMissingAndInvalidDatesRemainUnknown()
    {
        using var document = JsonDocument.Parse("""
            { "rateLimitResetCredits": { "availableCount": 5, "credits": [
                { "id": "one", "status": "available", "grantedAt": 1, "expiresAt": null },
                { "id": "one", "status": "available", "grantedAt": 1, "expiresAt": null },
                { "id": "two", "status": "available", "grantedAt": 1 },
                { "id": "three", "status": "available", "grantedAt": 1, "expiresAt": "invalid" },
                { "id": "four", "status": "available", "grantedAt": 1, "expiresAt": 2000000000 }
            ] } }
            """);
        var limits = CodexRateLimitsParser.Parse(document.RootElement);
        var resets = CreditDetails.From(limits, Now)!.Resets!;
        Assert.Equal(5, resets.Count);
        Assert.Equal(1, resets.NonExpiring);
        Assert.Equal(3, resets.UnknownExpiry);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(2000000000), Assert.Single(resets.Expirations));
    }

    [Fact]
    public void AModelWithoutUsableWindowsAddsNoSection()
    {
        var model = new UsageLimitBucket("internal", "Example", false,
            [new("5h limit", double.NaN, 300, null), new("Weekly limit", double.PositiveInfinity, 10_080, null),
                new("Invalid period", 10, -1, null)], null, null, null, null);
        Assert.Null(CreditDetails.From(new([General, model], null, null), Now));
    }

    [Fact]
    public void CountOnlyDoesNotAllocateOneRowPerCredit()
    {
        var resets = Project(General, new(long.MaxValue, null))!.Resets!;
        Assert.Equal(long.MaxValue, resets.Count);
        Assert.Empty(resets.Expirations);
    }

    [Fact]
    public void ExpirationsAreSortedByInstantAndOnlyIdenticalCardsAreDeduplicated()
    {
        var later = Card("later", 65);
        var first = Card("one", 10) with { Status = "AVAILABLE", GrantedAt = Now };
        var sameInstant = Card("two", 10) with { ExpiresAt = Now.AddMinutes(10).ToOffset(TimeSpan.FromHours(8)) };
        var source = new ResetCreditSummary(4, [later, first, sameInstant, later, Card("unknown", null)]);
        var resets = Project(General, source)!.Resets!;
        Assert.Equal(4, resets.Count);
        Assert.Equal([Now.AddMinutes(10), Now.AddMinutes(10), Now.AddMinutes(65)], resets.Expirations);
        Assert.Equal(["later", "one", "two", "later", "unknown"], source.Credits!.Select(card => card.Id));
    }

    [Fact]
    public void UsedFutureExpiredAndContradictoryCardsCannotSupplyDates()
    {
        RateLimitResetCredit[] cards =
        [
            Card("valid", 45), Card(" ", 1), Card("used", 1) with { Status = "consumed" },
            Card("future", 5) with { GrantedAt = Now.AddMinutes(1) }, Card("now", 0), Card("past", -1),
            Card("status", 2), Card("status", 2) with { Status = "used" },
            Card("conflict", 3), Card("conflict", 4), Card("conflict", 3),
            Card("partial", null), Card("partial", 6)
        ];
        foreach (var order in new[] { cards, cards.Reverse().ToArray() })
        {
            var resets = Project(General, new(5, order))!.Resets!;
            Assert.Equal(5, resets.Count);
            Assert.Equal(Now.AddMinutes(45), Assert.Single(resets.Expirations));
        }
    }

    [Fact]
    public void ExcessLiveIdsCannotBeResolvedByPickingTheEarliestOrIgnoringMissingDates()
    {
        foreach (var other in new[] { Card("second", 30), Card("second", null) })
        {
            var resets = Project(General, new(1, [Card("first", 15), other]))!.Resets!;
            Assert.Equal(1, resets.Count);
            Assert.Empty(resets.Expirations);
        }
    }
}
