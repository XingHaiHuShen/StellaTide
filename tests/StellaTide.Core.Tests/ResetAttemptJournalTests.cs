using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowFailuresDelayRetriesFromTheFailureTimeAcrossRestart(bool strict)
    {
        var context = new ResetContext(Account, Start.AddSeconds(60));
        foreach (var delay in new[] { 5, 20 })
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => ResetCreditRequest.SendAsync(Open(strict),
                (_, _, beforeSend, _) =>
                {
                    beforeSend();
                    _clock.Advance(7);
                    throw new OperationCanceledException();
                }, "one", context, default));
            var retry = Assert.Single(Open(strict).RestoreWindows());
            Assert.Equal(_clock.GetUtcNow().AddSeconds(delay), retry.RetryAt);
            _clock.Advance(delay - 1);
            Assert.Throws<InvalidOperationException>(() => Open(strict).GetOrCreate("one", context, out _));
            _clock.Advance(1);
        }
        Assert.NotEmpty(Open(strict).GetOrCreate("one", context, out var created));
        Assert.False(created);
        Assert.Null(Assert.Single(Open(strict).RestoreWindows()).RetryCreditId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowFailureDoesNotRetryOnOrAfterTheDeadline(bool strict)
    {
        var context = new ResetContext(Account, Start.AddSeconds(12));
        await Assert.ThrowsAsync<IOException>(() => ResetCreditRequest.SendAsync(Open(strict),
            (_, _, beforeSend, _) =>
            {
                beforeSend();
                _clock.Advance(7);
                throw new IOException();
            }, "one", context, default));
        Assert.Null(Assert.Single(Open(strict).RestoreWindows()).RetryCreditId);
        Assert.Throws<InvalidOperationException>(() => Open(strict).GetOrCreate("one", context, out _));
        Assert.NotEmpty(Open(strict).GetOrCreate("one", Manual(Card("one", 12)), out var created));
        Assert.False(created);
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

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, "selected")]
    [InlineData(false, "selected")]
    public void LateDetailsOnlyExtendTheOriginalAccountsConfirmedManualWindow(bool strict, string? id)
    {
        var journal = Open(strict);
        var manual = id is null ? Manual() : Manual(Card(id, 300));
        var key = journal.GetOrCreate(id, manual, out _);
        var pending = _file;
        Assert.True(journal.TrySaveResetGuards(Account, [Card("first", 50)]));
        Assert.Equal(pending, _file);
        Assert.Equal(key, journal.GetOrCreate(id, manual, out _));
        journal.Complete(id, manual, RateLimitResetOutcome.Reset);

        _clock.Advance(10);
        var confirmed = _file;
        Assert.True(journal.TrySaveResetGuards(Other, [Card("foreign", 60)]));
        Assert.True(journal.TrySaveResetGuards(Account,
            [Card("future", 60) with { GrantedAt = Start.AddSeconds(1) }, Card("late", 61)]));
        Assert.Equal(confirmed, _file);
        Assert.True(journal.TrySaveResetGuards(Account, [Card("first", 50)]));
        Assert.True(journal.TrySaveResetGuards(Account, [Card("last", 60)]));
        Assert.True(journal.TrySaveResetGuards(Account, [Card("first", 50)]));
        Assert.DoesNotContain("last", _file, StringComparison.Ordinal);

        _clock.Advance(51);
        var reopened = Open(strict);
        Assert.Equal(new ResetWindow(Account, Start.AddSeconds(60), ManualAt: Start),
            Assert.Single(reopened.RestoreWindows()));
        Assert.Throws<InvalidOperationException>(() =>
            reopened.GetOrCreate("overlap", new(Account, Start.AddMilliseconds(119_999)), out _));
        Assert.NotEmpty(reopened.GetOrCreate("independent", new(Account, Start.AddSeconds(120)), out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnsavedManualWindowSurvivesTheOriginalReceiptsExpiryAndCanBeRetried(bool strict)
    {
        var blocked = false;
        var journal = new ResetAttemptJournal(() => _file,
            value => _file = blocked ? throw new IOException() : value, _clock, strict: strict);
        journal.GetOrCreate(null, Manual(), out _);
        journal.Complete(null, Manual(), RateLimitResetOutcome.Reset);
        var original = _file;
        blocked = true;
        _clock.Advance(10);
        Assert.False(journal.TrySaveResetGuards(Account, [Card("first", 60)]));
        Assert.True(journal.TrySaveResetGuards(Other, null));
        Assert.Equal(original, _file);
        _clock.Advance(51);
        Assert.Null(journal.GetPending(Account));
        Assert.False(journal.TrySaveResetGuards(Account, null));
        Assert.Throws<InvalidOperationException>(() => journal.GetOrCreate("neighbor", new(Account, Start.AddSeconds(90)), out _));

        blocked = false;
        Assert.True(journal.TrySaveResetGuards(Account, null));
        Assert.Equal(Start.AddSeconds(60), Assert.Single(Open(strict).RestoreWindows()).Expiry);
        _clock.Advance(59);
        Assert.Empty(Open(strict).RestoreWindows());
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
    [InlineData(false)]
    [InlineData(true)]
    public void RecoveryMatchesOnlyTheOriginalAccountsVerifiedDatesBeforePruning(bool strict)
    {
        var original = Manual(Card("known", 40));
        Open(strict).GetOrCreate(null, original, out _);
        Open(strict).Complete(null, original, RateLimitResetOutcome.Reset);
        var before = _file;
        var locked = true;
        var readOnly = true;
        var journal = new ResetAttemptJournal(() => locked ? throw new IOException() : _file,
            value => _file = readOnly ? throw new UnauthorizedAccessException() : value, _clock, strict: strict);
        _clock.Advance(10);
        UsageRateLimits Reading(string key, params RateLimitResetCredit[] cards) =>
            new([], null, new(cards.Length, cards)) { AccountKey = key };
        Assert.Throws<IOException>(() => journal.RestoreWindows(Reading(Other, Card("other", 60))));
        Assert.Throws<IOException>(() => journal.RestoreWindows(Reading(Account, Card("valid", 50),
            Card("early", 20), Card("late", 61), Card("new", 60) with { GrantedAt = Start.AddSeconds(1) },
            Card("wrong", 59) with { IsCodexRateLimitReset = false })));
        locked = false;
        _clock.Advance(91);
        // A Mac pending-state check or a manual action may read first.
        Assert.Throws<UnauthorizedAccessException>(() => journal.GetPending(Account));
        Assert.Equal(before, _file);
        readOnly = false;
        Assert.Null(journal.GetPending(Account));
        Assert.Equal(Start.AddSeconds(50), Assert.Single(Open(strict).RestoreWindows()).Expiry);
        Assert.DoesNotContain("valid", _file, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => journal.GetOrCreate("overlap", new(Account, Start.AddSeconds(109)), out _));
        Assert.NotEmpty(journal.GetOrCreate("adjacent", new(Account, Start.AddSeconds(110)), out _));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FailureToSaveTheLongerRetryDelayKeepsTheOriginalReservationAndBlocksEarlyReuse(
        bool strict, bool pruneOther)
    {
        if (pruneOther)
        {
            _clock.Advance(-54);
            var manual = Manual() with { AccountKey = Other };
            Open(strict).GetOrCreate(null, manual, out _);
            Open(strict).Complete(null, manual, RateLimitResetOutcome.Reset);
            _clock.Advance(54);
        }
        var context = new ResetContext(Account, Start.AddSeconds(60));
        var blocked = false;
        var journal = new ResetAttemptJournal(() => _file,
            value => _file = blocked ? throw new IOException() : value, _clock, strict: strict);
        await Assert.ThrowsAsync<IOException>(() => ResetCreditRequest.SendAsync(journal,
            (_, _, beforeSend, _) =>
            {
                beforeSend();
                _clock.Advance(7);
                blocked = true;
                throw new OperationCanceledException();
            }, "one", context, default));
        using (var saved = JsonDocument.Parse(_file!))
        {
            var entry = saved.RootElement.EnumerateArray().Single(e => e.GetProperty("AccountKey").GetString() == Account);
            Assert.Equal(Start.AddSeconds(5), entry.GetProperty("RetryAt").GetDateTimeOffset());
        }
        Assert.True(journal.TrySaveResetGuards(Other, null));
        Assert.False(journal.TrySaveResetGuards(Account, null));
        blocked = false;
        Assert.Throws<InvalidOperationException>(() => journal.GetOrCreate("one", context, out _));
        Assert.True(journal.TrySaveResetGuards(Account, null));
        Assert.Equal(Start.AddSeconds(12), Open(strict).GetPending(Account)!.RetryAt);
        _clock.Advance(5);
        Assert.NotEmpty(Open(strict).GetOrCreate("one", context, out var created));
        Assert.False(created);
    }

    [Fact]
    public void PendingCheckBetweenBlockedStartupReadsDoesNotDiscardLaterEvidence()
    {
        Open().GetOrCreate(null, Manual(), out _);
        Open().Complete(null, Manual(), RateLimitResetOutcome.Reset);
        var locked = true;
        var journal = new ResetAttemptJournal(() => locked ? throw new IOException() : _file,
            value => _file = value, _clock);
        Assert.Throws<IOException>(() => journal.RestoreWindows());
        locked = false;
        Assert.Null(journal.GetPending(Account));
        locked = true;
        _clock.Advance(10);
        var reading = new UsageRateLimits([], null, new(1, [Card("first", 60)])) { AccountKey = Account };
        Assert.Throws<IOException>(() => journal.RestoreWindows(reading));
        locked = false;
        _clock.Advance(51);
        Assert.Equal(Start.AddSeconds(60), Assert.Single(journal.RestoreWindows()).Expiry);
        Assert.Equal(Start.AddSeconds(60), Assert.Single(Open().RestoreWindows()).Expiry);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    [InlineData("not json")]
    [InlineData("""[{"CreditId":null,"IdempotencyKey":"old"}]""")]
    [InlineData("""[{"IdempotencyKey":"00000000-0000-0000-0000-000000000001","AccountKey":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","ManualAt":"1970-01-01T00:00:00Z"}]""")]
    public void CorruptOrUnscopedPendingStateBlocksRestorationAndRequests(string content)
    {
        _file = content;
        var journal = Open();
        Assert.Throws<InvalidDataException>(() => journal.RestoreWindows());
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
    public void CompatibilityModePreservesALegacyManualKeyWhenReservingAnAutomaticAttempt()
    {
        _file = """[{"CreditId":"one","IdempotencyKey":"old"}]""";
        Assert.Equal("old", Open(strict: false).GetOrCreate("one", new(Account, Start.AddSeconds(60)), out _));
        Assert.Equal(new ResetWindow(Account, Start.AddSeconds(60), "one", null, 1, Start.AddSeconds(5)),
            Assert.Single(Open(false).RestoreWindows()));
        using var parsed = JsonDocument.Parse(_file);
        Assert.Equal(["CreditId", "IdempotencyKey", "AccountKey", "AutomaticExpiry", "AutomaticAttempts", "RetryAt"],
            parsed.RootElement[0].EnumerateObject().Select(item => item.Name));
        Assert.True(ResetAttemptJournal.ConflictsWithLegacy(_file, null));
        Assert.False(ResetAttemptJournal.ConflictsWithLegacy(_file, "other"));
        Assert.Throws<InvalidOperationException>(() => Open(false).GetOrCreate("one", new(Other), out _));
    }

    [Fact]
    public void LegacyAutomaticRequestKeepsItsKeyAndCountsTheOriginalSubmission()
    {
        var context = new ResetContext(Account, Start.AddSeconds(60));
        _file = JsonSerializer.Serialize(new[]
        {
            new { CreditId = "one", IdempotencyKey = "old", AccountKey = Account, context.AutomaticExpiry }
        });
        var original = _file;
        Assert.Equal(1, Assert.Single(Open(false).RestoreWindows()).AutomaticAttempts);
        Assert.Equal(original, _file);
        Assert.Equal("old", Open(false).GetOrCreate("one", context, out _));
        Assert.Equal(new ResetWindow(Account, context.AutomaticExpiry, "one", null, 2, Start.AddSeconds(20)),
            Assert.Single(Open(false).RestoreWindows()));
        Assert.Throws<InvalidOperationException>(() => Open(false).GetOrCreate("one", context, out _));
        _clock.Advance(20);
        Assert.Equal("old", Open(false).GetOrCreate("one", context, out _));
        Assert.Null(Assert.Single(Open(false).RestoreWindows()).RetryCreditId);
        Assert.Throws<InvalidOperationException>(() => Open(false).GetOrCreate("one", context, out _));
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = Start;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }
}
