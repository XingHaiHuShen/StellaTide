using System.Text.Json;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Core.Tests;

public sealed class ResetCreditSelectionTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000);
    private static readonly string Account = new('A', 64);
    private static readonly UsageLimitBucket General = new("codex", "Codex", true,
        [new("5h limit", 30, 300, Now.AddHours(1))], null, null, null, null);

    private static RateLimitResetCredit Card(string id, int minutes = 10) =>
        new(id, "available", Now, Now.AddMinutes(minutes), "private title", "private description")
            { IsCodexRateLimitReset = true };

    private static UsageRateLimits Limits(long count, params RateLimitResetCredit[] cards) =>
        new([General], "private plan", new(count, cards)) { AccountKey = Account };

    private static UsageRateLimits Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return CodexRateLimitsParser.Parse(document.RootElement);
    }

    private static UsageRateLimits Project(UsageRateLimits limits) =>
        ResetCreditSelection.For(limits, limits.Limits, Now);

    [Fact]
    public void SelectionUsesOnlyTheGeneralWindowsAndTheMinimumDataForEachVerifiedCard()
    {
        var original = General with
        {
            Credits = new(true, false, "private amount"),
            IndividualLimit = new("1", "25", 96, Now),
            ReachedState = "private state", SpendControlReached = true
        };
        var card = Card("private-id");
        var raw = Limits(2, card) with { Limits = [original, General with { IsGeneral = false }] };
        var windows = new UsageSnapshot(raw, Now);
        Assert.Same(raw, windows.ResetLimits);
        var source = Project(raw);
        Assert.Equal(Account, source.AccountKey);
        Assert.Null(source.PlanType);
        var bucket = Assert.Single(source.Limits);
        Assert.Same(Assert.Single(General.Windows), Assert.Single(bucket.Windows));
        Assert.Null(bucket.Credits);
        Assert.Null(bucket.IndividualLimit);
        Assert.Null(bucket.ReachedState);
        Assert.Null(bucket.SpendControlReached);
        Assert.Equal(2, source.ResetCredits!.AvailableCount);
        Assert.Equal(card with { Title = null, Description = null }, Assert.Single(source.ResetCredits.Credits!));
        Assert.Same(card, Assert.Single(raw.ResetCredits!.Credits!));

        var snapshot = new UsageSnapshot(new([General], null, null), Now)
        {
            ResetSource = source,
            ReadOnlyDetails = CreditDetails.From(raw, Now)
        };
        Assert.Same(source, snapshot.ResetLimits);
        foreach (var output in new[] { snapshot.ToString(), JsonSerializer.Serialize(snapshot),
                     JsonSerializer.Serialize(snapshot.ReadOnlyDetails) })
        {
            Assert.DoesNotContain(Account, output);
            Assert.DoesNotContain(card.Id, output);
            Assert.DoesNotContain(card.Title!, output);
            Assert.DoesNotContain(card.Description!, output);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void UnverifiedAccountsKeepOnlyTheCountAndCannotRequestTheNextCredit(string? key)
    {
        foreach (var raw in new[] { Limits(1), Limits(1, Card("private-id")) })
        {
            var source = Project(raw with { AccountKey = key });
            Assert.Null(source.AccountKey);
            Assert.Equal(1, source.ResetCredits!.AvailableCount);
            Assert.Empty(source.ResetCredits.Credits!);
        }
    }

    [Theory]
    [InlineData("""{"availableCount":2}""", true)]
    [InlineData("""{"availableCount":2,"credits":null}""", true)]
    [InlineData("""{"availableCount":2,"credits":[]}""", true)]
    [InlineData("""{"availableCount":0,"credits":[]}""", false)]
    [InlineData("""{"availableCount":2,"credits":"invalid"}""", false)]
    [InlineData("""{"availableCount":2,"credits":{}}""", false)]
    [InlineData("""{"availableCount":2,"credits":42}""", false)]
    [InlineData("""{"availableCount":2,"credits":[{}]}""", false)]
    [InlineData("""{"availableCount":2,"credits":[null]}""", false)]
    public void OnlyARealCountWithoutDetailsPermitsServerSelection(string summary, bool allowed)
    {
        var raw = Parse("{\"accountId\":\"example\",\"rateLimitResetCredits\":" + summary + "}") with { Limits = [General] };
        var selection = Assert.IsType<ResetCreditSummary>(Project(raw).ResetCredits);
        Assert.Equal(raw.ResetCredits!.AvailableCount, selection.AvailableCount);
        if (allowed) Assert.Null(selection.Credits);
        else Assert.Empty(selection.Credits!);
    }

    [Fact]
    public void CardDetailsAndCountsDoNotReplaceACurrentGeneralWindow()
    {
        var weekly = new UsageWindow("Weekly", 0, 10_080, Now.AddMinutes(1));
        foreach (var raw in new[] { Limits(1), Limits(1, Card("one")) })
        {
            foreach (UsageLimitBucket[] invalid in new UsageLimitBucket[][]
            {
                [], [General with { Windows = [] }], [General with { IsGeneral = false }],
                [General with { Windows = [weekly with { ResetsAt = Now }] }]
            })
            {
                var projected = Project(raw with { Limits = invalid });
                Assert.Equal(1, projected.ResetCredits!.AvailableCount);
                Assert.Empty(projected.ResetCredits.Credits!);
                Assert.False(new UsageSnapshot(raw, Now) { ResetSource = projected }.CanUseNextReset);
                Assert.Equal(Account, projected.AccountKey);
                Assert.False(ResetCreditSelection.HasGeneralWindow(projected, Now));
            }
            var valid = Project(raw with { Limits = [General with { Windows = [weekly] }] });
            Assert.NotNull(valid.ResetCredits);
            Assert.True(ResetCreditSelection.HasGeneralWindow(valid, Now));
            Assert.False(ResetCreditSelection.HasGeneralWindow(valid, Now, requireUsage: true));
            Assert.False(ResetCreditSelection.HasGeneralWindow(valid, Now.AddMinutes(1)));
        }
    }

    [Fact]
    public void MalformedModelWindowMakesEvenAnIdentifiedGeneralReadingDisplayOnly()
    {
        var raw = Parse("""
            {"accountId":"test","rateLimitsByLimitId":{
                "codex":{"primary":{"usedPercent":49}},
                "model":{"primary":{"usedPercent":"bad"}}},
             "rateLimitResetCredits":{"availableCount":1}}
            """);
        Assert.True(raw.HasMalformedWindows);
        Assert.Equal(51, Assert.Single(new UsageSnapshot(raw, Now).GeneralWindows).RemainingPercent);
        var safe = Project(raw);
        Assert.Equal(raw.AccountKey, safe.AccountKey);
        Assert.Null(safe.ResetCredits);
        Assert.Empty(safe.Limits);
    }

    [Fact]
    public void MissingAndInvalidCountsAuthorizeNothing()
    {
        Assert.Null(Project(Limits(1) with { ResetCredits = null }).ResetCredits);
        var raw = Parse("""{"accountId":"example","rateLimitResetCredits":{"availableCount":-1}}""") with { Limits = [General] };
        Assert.Equal(0, raw.ResetCredits!.AvailableCount);
        Assert.Null(Project(raw).ResetCredits);
    }

    [Fact]
    public void SortsTiedDatesByExactIdAndRequiresExplicitNullForANonExpiringCredit()
    {
        var raw = Parse("""
            { "accountId":"example", "rateLimitResetCredits": { "availableCount":8, "credits":[
                {"id":"forever","status":"available","resetType":"codexRateLimits","grantedAt":10,"expiresAt":null},
                {"id":"lost","status":"available","resetType":"codexRateLimits","grantedAt":10},
                {"id":"invalid","status":"available","resetType":"codexRateLimits","grantedAt":10,"expiresAt":"invalid"},
                {"id":"b","status":"available","resetType":"codexRateLimits","grantedAt":10,"expiresAt":1900000030},
                {"id":"未命名 1","status":"available","resetType":"codexRateLimits","grantedAt":10,"expiresAt":1900000020},
                {"id":"a","status":"available","resetType":"codexRateLimits","grantedAt":10,"expiresAt":1900000030},
                {"id":"a","status":"available","resetType":"codexRateLimits","grantedAt":10,"expiresAt":1900000030},
                {"id":"unknown","status":"available","resetType":"other","grantedAt":10,"expiresAt":1900000040},
                {"id":"untyped","status":"available","grantedAt":10,"expiresAt":1900000050}
            ]}}
            """);
        var choices = Project(raw with { Limits = [General] }).ResetCredits!.Credits!;
        Assert.Equal(["未命名 1", "a", "b", "forever"], choices.Select(card => card.Id));
        Assert.True(choices[^1].HasNoExpiry);
        Assert.Null(choices[^1].ExpiresAt);
        var display = CreditDetails.From(raw, Now)!.Resets!;
        Assert.Equal([20d, 30d, 30d, 40d, 50d], display.Expirations.Select(date => (date - Now).TotalSeconds));
        Assert.Equal(1, display.NonExpiring);
        Assert.Equal(2, display.UnknownExpiry);
    }

    [Fact]
    public void ARejectedDuplicateMustNotAuthorizeAnOtherwiseValidCard()
    {
        var raw = Parse("""
            { "accountId":"example", "rateLimitResetCredits": { "availableCount":1, "credits":[
                {"id":"one","status":"available","resetType":"codexRateLimits","grantedAt":10,"expiresAt":1900000010},
                {"id":"one","status":"used"}
            ]}}
            """);
        Assert.Single(raw.ResetCredits!.Credits!);
        Assert.Empty(Project(raw with { Limits = [General] }).ResetCredits!.Credits!);
        Assert.Empty(CreditDetails.From(raw, Now)!.Resets!.Expirations);
    }

    [Fact]
    public void InvalidIdsCannotBeTrimmedOrRedeemedByOmittingTheId()
    {
        foreach (var id in new[] { "", " ", " id", "id ", "x\0y", "x\ny", "x\u200by", "x\u202ey", "x\ud800",
                     "x\u3164y", "x\u2800y", new string('a', 257) })
        {
            var selection = Project(Limits(1, Card(id))).ResetCredits!;
            Assert.Empty(selection.Credits!);
        }
    }

    [Fact]
    public void ContradictoryOrIneligibleCardsNeverAuthorizeAnotherCardOrACountOnlyFallback()
    {
        var card = Card("one");
        foreach (var other in new[]
        {
            card with { IsCodexRateLimitReset = false }, card with { GrantedAt = Now.AddSeconds(-1) },
            card with { GrantedAt = Now.AddSeconds(1) }, card with { Status = "used" },
            card with { ExpiresAt = Now }, card with { ExpiresAt = Now.AddMinutes(1) },
            card with { ExpiresAt = null, HasNoExpiry = true }, card with { ExpiresAt = null }, Card("excess")
        })
        {
            Assert.Empty(Project(Limits(1, card, other)).ResetCredits!.Credits!);
            Assert.Empty(Project(Limits(1, other, card)).ResetCredits!.Credits!);
        }
        var partial = Limits(3, card, Card("expired", 0), Card("future") with { GrantedAt = Now.AddMinutes(1) });
        Assert.Equal(card.Id, Assert.Single(Project(partial).ResetCredits!.Credits!).Id);
    }

    [Theory]
    [InlineData("""{"usedPercent":49}""", true)]
    [InlineData("""{"usedPercent":49,"windowDurationMins":null}""", true)]
    [InlineData("""{"usedPercent":49,"resetsAt":null}""", true)]
    [InlineData("""{"usedPercent":49,"resetsAt":1900000001}""", true)]
    [InlineData("""{"usedPercent":49,"resetsAt":1900000000}""", false)]
    [InlineData("""{"usedPercent":49,"resetsAt":9223372036854775807}""", false)]
    [InlineData("""{"usedPercent":49,"resetsAt":"invalid"}""", false)]
    [InlineData("""{"usedPercent":49,"windowDurationMins":-1}""", false)]
    [InlineData("""{"usedPercent":-1}""", false)]
    [InlineData("""{"usedPercent":101}""", false)]
    public void ResetPreflightExcludesInvalidUsageWithoutChangingTheDisplay(string window, bool eligible)
    {
        var raw = Parse("{\"rateLimits\":{\"primary\":" + window + "}}");
        var normalized = Assert.Single(Assert.Single(raw.Limits).Windows);
        var filtered = Project(raw).Limits.SelectMany(bucket => bucket.Windows);
        if (eligible) Assert.Same(normalized, Assert.Single(filtered));
        else Assert.Empty(filtered);
        Assert.Same(normalized, Assert.Single(new UsageSnapshot(raw, Now).GeneralWindows));
    }
}
