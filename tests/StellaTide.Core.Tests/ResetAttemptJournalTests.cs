using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Core.Tests;

public sealed class ResetAttemptJournalTests
{
    private static readonly string Account = new('A', 64);
    private static readonly string Other = new('B', 64);
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private readonly Clock _clock = new();
    private string? _file;

    private ResetAttemptJournal Open(bool strict = true) => new(() => _file, value => _file = value, _clock, strict: strict);

    private static RateLimitResetCredit Card(string id, int? seconds) =>
        new(id, "available", Start.AddDays(-1), seconds.HasValue ? Start.AddSeconds(seconds.Value) : null,
            "sensitive title", "sensitive description") { IsCodexRateLimitReset = true, HasNoExpiry = !seconds.HasValue };

    private ResetContext Manual(params RateLimitResetCredit[] cards) =>
        new(Account) { ManualAt = _clock.GetUtcNow(), ManualCredits = cards };

    [Theory]
    [InlineData(null)]
    [InlineData("one")]
    public void ManualUncertaintyPermitsOnlyTheSameManualRequestAcrossRestarts(string? id)
    {
        var context = Manual(Card("one", null), Card("other", 60));
        var key = Open().GetOrCreate(id, context, out var created);
        Assert.True(created);
        Assert.DoesNotContain("sensitive", _file, StringComparison.Ordinal);
        Assert.DoesNotContain("other", _file, StringComparison.Ordinal);
        var restored = Open();
        Assert.Equal(new PendingReset(id, null), restored.GetPending(Account));
        Assert.Null(Assert.Single(restored.RestoreWindows()).RetryCreditId);
        Assert.Throws<InvalidOperationException>(() => restored.GetOrCreate("one", new(Account, Start.AddSeconds(60)), out _));
        _clock.Advance(86_400);
        Assert.Throws<InvalidOperationException>(() => restored.GetOrCreate(id is null ? "one" : null, Manual(), out _));
        Assert.Throws<InvalidOperationException>(() => restored.GetOrCreate("other", Manual(), out _));
        Assert.Equal(key, restored.GetOrCreate(id, Manual(), out created));
        Assert.False(created);
        restored.Complete(id, Manual(), RateLimitResetOutcome.NoCredit);
        Assert.Null(Open().GetPending(Account));
        Assert.NotEqual(key, Open().GetOrCreate("other", Manual(), out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("same")]
    public void AccountsNeverShareKeysOrClearOneAnothersRequests(string? id)
    {
        var first = Open().GetOrCreate(id, Manual(), out _);
        var other = Manual() with { AccountKey = Other };
        Assert.Null(Open().GetPending(Other));
        Assert.NotEqual(first, Open().GetOrCreate(id, other, out var created));
        Assert.True(created);
        Open().Complete(id, other, RateLimitResetOutcome.NothingToReset);
        Assert.Null(Open().GetPending(Other));
        Assert.Equal(first, Open().GetOrCreate(id, Manual(), out _));
        Assert.Throws<ResetAccountChangedException>(() => Open().GetOrCreate(id, default, out _));
        Assert.Throws<ResetAccountChangedException>(() => Open().GetOrCreate(id, new("raw-account"), out _));
    }

    [Fact]
    public void CountOnlyRetryWithNewDetailsRequiresTheOriginalPendingKey()
    {
        var retry = Manual(Card("one", 45)) with { RetryPending = true };
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate(null, retry, out _));
        Assert.Null(_file);
        var original = Open().GetOrCreate(null, Manual(), out _);
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate(null, retry with { AccountKey = Other }, out _));
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("one", retry, out _));
        Assert.Equal(original, Open().GetOrCreate(null, retry, out var created));
        Assert.False(created);
        Assert.Throws<ArgumentOutOfRangeException>(() => Open().Complete(null, retry, (RateLimitResetOutcome)42));
        Assert.Equal(original, Open().GetOrCreate(null, retry, out _));
        Open().Complete(null, retry, RateLimitResetOutcome.AlreadyRedeemed);
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate(null, retry, out _));
    }

    [Fact]
    public void AnUndatedManualRequestDoesNotAcquireAnExpiryFromAChangedCard()
    {
        var original = Manual(Card("one", null));
        var key = Open().GetOrCreate("one", original, out _);
        var changed = Manual(Card("one", 120)) with { RetryPending = true };
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("one", changed, out _));
        _clock.Advance(200);
        Assert.Equal(key, Open().GetOrCreate("one", Manual(Card("one", null)), out _));
    }

    [Fact]
    public void RetryingAnExpiredOrChangedManualCreditCannotCreateANewRequest()
    {
        Open().GetOrCreate("one", Manual(Card("one", 120)), out _);
        var retry = Manual(Card("one", 180)) with { RetryPending = true };
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("one", retry, out _));
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("one", Manual(Card("one", null)), out _));
        _clock.Advance(120);
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("one", retry, out _));
        Assert.Null(Open().GetPending(Account));
        Assert.NotEmpty(Open().GetOrCreate("another", Manual(), out _));
    }

    [Fact]
    public void AutomaticRetryBudgetDeadlineAndBackoffSurviveEveryRestart()
    {
        var due = Start.AddSeconds(60);
        var automatic = new ResetContext(Account, due);
        var key = Open().GetOrCreate("one", automatic, out _);
        Assert.Equal(new ResetWindow(Account, due, "one", null, 1, Start.AddSeconds(5)),
            Assert.Single(Open().RestoreWindows()));
        _clock.Advance(4);
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("one", automatic, out _));
        _clock.Advance(1);
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("one", new(Account, due.AddSeconds(1)), out _));
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("other", automatic, out _));
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate(null, Manual(), out _));
        Assert.Equal(key, Open().GetOrCreate("one", automatic, out var created));
        Assert.False(created);
        Assert.Equal(new PendingReset("one", due, 2, Start.AddSeconds(25)), Open().GetPending(Account));
        _clock.Advance(19);
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("one", automatic, out _));
        _clock.Advance(1);
        Assert.Equal(key, Open().GetOrCreate("one", automatic, out _));
        _clock.Advance(20);
        Assert.Equal(new PendingReset("one", due, 3), Open().GetPending(Account));
        Assert.Null(Assert.Single(Open().RestoreWindows()).RetryCreditId);
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("one", automatic, out _));
        Assert.Equal(key, Open().GetOrCreate("one", Manual(Card("one", 60)), out _));
    }

    [Fact]
    public void ManualRetryOfAutomaticRequestDisarmsBackgroundRetriesAndKeepsTheOriginalKey()
    {
        var automatic = new ResetContext(Account, Start.AddSeconds(40));
        var key = Open().GetOrCreate("one", automatic, out _);
        _clock.Advance(5);
        Assert.Equal(key, Open().GetOrCreate("one", Manual(Card("one", 40), Card("other", 60)), out _));
        Assert.Equal(new PendingReset("one", null, 1, ManualExpiry: Start.AddSeconds(40)), Open().GetPending(Account));
        Assert.Null(Assert.Single(Open().RestoreWindows()).RetryCreditId);
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("one", automatic, out _));
        _clock.Advance(35);
        Assert.Null(Open().GetPending(Account));
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("other", new(Account, Start.AddSeconds(99)), out _));
        Assert.NotEqual(key, Open().GetOrCreate("other", Manual(), out _));
    }

    [Fact]
    public void AConfirmedDatedCardBlocksOnlyItsOwnIdUntilItsExpiry()
    {
        var context = Manual(Card("first", 300), Card("second", 300));
        Open().GetOrCreate("first", context, out _);
        Open().Complete("first", context, RateLimitResetOutcome.Reset);
        _clock.Advance(240);
        var automatic = new ResetContext(Account, Start.AddSeconds(300));
        Assert.Null(Open().GetPending(Account, out var redeemed));
        Assert.Equal("first", Assert.Single(redeemed));
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("first", automatic, out _));
        Assert.NotEmpty(Open().GetOrCreate("second", automatic, out _));
        Open().Complete("second", automatic, RateLimitResetOutcome.NoCredit);
        _clock.Advance(60);
        Assert.Null(Open().GetPending(Account, out redeemed));
        Assert.Empty(redeemed);
        Assert.Equal("[]", _file);
    }

    [Fact]
    public void ManualCreditExpiryReleasesOnlyIndependentWindows()
    {
        Open().GetOrCreate("one", Manual(Card("one", 20), Card("neighbor", 30)), out _);
        _clock.Advance(19);
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("other", Manual(), out _));
        _clock.Advance(1);
        Assert.Null(Open().GetPending(Account));
        _clock.Advance(10);
        Assert.Throws<InvalidOperationException>(() =>
            Open().GetOrCreate("near", new(Account, Start.AddMilliseconds(89_999)), out _));
        Assert.NotEmpty(Open().GetOrCreate("independent", new(Account, Start.AddSeconds(90)), out _));
    }

    [Fact]
    public void AShortRemainingLifetimeCannotScheduleARetryAtExpiry()
    {
        Open().GetOrCreate("one", new(Account, Start.AddSeconds(5)), out _);
        Assert.Equal(new PendingReset("one", Start.AddSeconds(5), 1), Open().GetPending(Account));
        Assert.Null(Assert.Single(Open().RestoreWindows()).RetryCreditId);
        _clock.Advance(5);
        Assert.Null(Open().GetPending(Account));
        _clock.Advance(60);
        Assert.Empty(Open().RestoreWindows());
        Assert.Equal("[]", _file);
    }

    [Theory]
    [InlineData(RateLimitResetOutcome.AlreadyRedeemed)]
    [InlineData(RateLimitResetOutcome.Reset)]
    public void ConfirmedCountOnlyRequestProtectsTheLastMinuteEvenWhenDetailsArriveLater(RateLimitResetOutcome outcome)
    {
        Open().GetOrCreate(null, Manual(), out _);
        Open().Complete(null, Manual(), outcome);
        Assert.Null(Open().GetPending(Account));
        Assert.Equal(new ResetWindow(Account, null, null, Start), Assert.Single(Open().RestoreWindows()));
        _clock.Advance(20);
        Assert.Throws<InvalidOperationException>(() => Open().GetOrCreate("late", new(Account, Start.AddSeconds(60)), out _));
        Assert.NotEmpty(Open().GetOrCreate("new", new(Account, Start.AddSeconds(60)) { GrantedAt = Start.AddSeconds(1) }, out _));
    }

    [Fact]
    public void FailedWritesAndMissingStorageCannotLoseTheReservedKey()
    {
        var failed = new ResetAttemptJournal(() => _file, _ => throw new IOException(), _clock);
        Assert.Throws<IOException>(() => failed.GetOrCreate("one", Manual(), out _));
        Assert.Null(failed.GetPending(Account));
        var journal = Open();
        var key = journal.GetOrCreate("one", Manual(), out _);
        var saved = _file;
        Assert.Throws<IOException>(() => failed.Complete("one", Manual(), RateLimitResetOutcome.Reset));
        Assert.Equal(key, Open().GetOrCreate("one", Manual(), out _));
        _file = null;
        Assert.Throws<InvalidDataException>(() => journal.GetPending(Account));
        Assert.Throws<InvalidDataException>(() => journal.GetOrCreate("one", Manual(), out _));
        _file = "[]";
        Assert.Throws<InvalidDataException>(() => journal.GetOrCreate("one", Manual(), out _));
        _file = saved;
        Assert.Equal(key, journal.GetOrCreate("one", Manual(), out _));
    }

    [Fact]
    public void RollingBackTheLastReservationCannotReopenAnAutomaticRetry()
    {
        var journal = Open();
        var context = new ResetContext(Account, Start.AddSeconds(60));
        journal.GetOrCreate("one", context, out _);
        var first = _file;
        _clock.Advance(5);
        journal.GetOrCreate("one", context, out _);
        var second = _file;
        _file = first;
        Assert.Throws<InvalidDataException>(() => journal.GetOrCreate("one", context, out _));
        _file = second;
        Assert.Equal(2, journal.GetPending(Account)!.AutomaticAttempts);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    [InlineData("not json")]
    [InlineData("""[{"CreditId":null,"IdempotencyKey":"old"}]""")]
    [InlineData("""[{"IdempotencyKey":"00000000-0000-0000-0000-000000000001","AccountKey":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","ManualAt":"1970-01-01T00:00:00Z"}]""")]
    public void CorruptOrUnscopedPendingStateBlocksRequestsWithoutBreakingStartup(string content)
    {
        _file = content;
        var journal = Open();
        Assert.Empty(journal.RestoreWindows());
        Assert.Throws<InvalidDataException>(() => journal.GetPending(Account));
        Assert.Throws<InvalidDataException>(() => journal.GetOrCreate(null, Manual(), out _));
        Assert.Equal(content, _file);
    }

    [Fact]
    public void InvalidRetryMetadataNeverResetsTheBudget()
    {
        var context = new ResetContext(Account, Start.AddSeconds(60));
        Open().GetOrCreate("one", context, out _);
        var saved = _file!;
        foreach (var replacement in new[] { "0", "4", "1,\"AutomaticAttempts\":1" })
        {
            _file = saved.Replace("\"AutomaticAttempts\":1", "\"AutomaticAttempts\":" + replacement, StringComparison.Ordinal);
            Assert.Throws<InvalidDataException>(() => Open().GetOrCreate("one", context, out _));
        }
    }

    [Fact]
    public void CompatibilityModeRetainsLegacyShapeAndCanPromoteAManualKey()
    {
        _file = """[{"CreditId":"one","IdempotencyKey":"old"}]""";
        Assert.Equal("old", Open(strict: false).GetOrCreate("one", new(Account, Start.AddSeconds(60)), out _));
        Assert.Equal(new ResetWindow(Account, Start.AddSeconds(60), "one"), Assert.Single(Open(false).RestoreWindows()));
        using var parsed = JsonDocument.Parse(_file);
        Assert.Equal(["CreditId", "IdempotencyKey", "AccountKey", "AutomaticExpiry"],
            parsed.RootElement[0].EnumerateObject().Select(item => item.Name));
        Assert.True(ResetAttemptJournal.ConflictsWithLegacy(_file, null));
        Assert.False(ResetAttemptJournal.ConflictsWithLegacy(_file, "other"));
        Assert.Throws<InvalidOperationException>(() => Open(false).GetOrCreate("one", new(Other), out _));
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = Start;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }
}
