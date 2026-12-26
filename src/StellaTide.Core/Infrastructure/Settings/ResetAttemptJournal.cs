using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Settings;

// Never give the UI an idempotency key. A null CreditId is a count-only request.
internal sealed record PendingReset(string? CreditId, DateTimeOffset? AutomaticExpiry,
    int AutomaticAttempts = 0, DateTimeOffset? RetryAt = null, DateTimeOffset? ManualExpiry = null)
{
    internal DateTimeOffset? Expiry => AutomaticExpiry ?? ManualExpiry;
}

// The platform owns the storage location, access checks and atomic replacement.
// Windows retains its existing file format and manual/automatic retry policy.
internal sealed class ResetAttemptJournal(
    Func<string?> read, Action<string> write, TimeProvider? clock = null,
    Action<string?>? checkLegacy = null, bool strict = true)
{
    private static readonly JsonSerializerOptions StrictJson = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly Lock _sync = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<Attempt, Attempt> _unsavedGuards = [];
    private readonly HashSet<(string Account, DateTimeOffset GrantedAt, DateTimeOffset Expiry)> _unmatched = [];
    private List<Attempt>? _attempts;

    internal Func<string> PendingMessage { private get; init; } = () => "A reset is already pending.";
    internal Func<string> NoCreditMessage { private get; init; } = () => "The credit is unavailable.";

    internal bool IsAvailableNow(RateLimitResetCredit card)
    {
        var now = _clock.GetUtcNow();
        return card.GrantedAt <= now && !(card.ExpiresAt <= now);
    }

    internal PendingReset? GetPending(string accountKey) => GetPending(accountKey, out _);

    internal PendingReset? GetPending(string accountKey, out IReadOnlySet<string> redeemed)
    {
        lock (_sync)
        {
            var attempts = GetAttempts();
            var now = _clock.GetUtcNow();
            redeemed = attempts.Where(entry => entry.AccountKey == accountKey && entry.Redeemed && entry.CreditId != null)
                .Select(entry => entry.CreditId!).ToHashSet(StringComparer.Ordinal);
            var pending = attempts.Find(entry => entry.AccountKey == accountKey && entry.IsPending(now));
            return pending is null ? null : new PendingReset(pending.CreditId,
                pending.ManualAt is null ? pending.AutomaticExpiry : null, pending.AutomaticAttempts, pending.RetryAt,
                pending.ManualAt is null ? null : pending.ManualCreditExpiry ?? pending.AutomaticExpiry);
        }
    }

    internal IReadOnlyList<ResetWindow> RestoreWindows(UsageRateLimits? reading = null)
    {
        lock (_sync)
        {
            // While the first read is blocked, a card can appear and then
            // disappear. Retain only the dates needed to match a receipt.
            if (reading is { AccountKey: { } account, ResetCredits.Credits: { } cards })
            {
                var observed = _clock.GetUtcNow();
                _unmatched.RemoveWhere(item => observed - item.Expiry >= ResetContext.LeadTime);
                foreach (var card in cards)
                {
                    if (ResetContext.InWindow(card, observed) && card.ExpiresAt is { } expiry)
                        _unmatched.Add((account, card.GrantedAt, expiry));
                }
            }
            var attempts = GetAttempts();
            var now = _clock.GetUtcNow();
            var windows = new List<ResetWindow>();
            foreach (var entry in attempts.Where(entry => entry.Redeemed || now - entry.WindowExpiry < ResetContext.LeadTime))
            {
                var retry = !entry.Redeemed && (strict ? entry.RetryAt.HasValue && entry.IsPending(now)
                    : entry.AutomaticAttempts == 0 || entry.RetryAt.HasValue);
                var window = new ResetWindow(entry.AccountKey!, entry.WindowExpiry,
                    retry ? entry.CreditId : null, entry.Redeemed || strict ? entry.ManualAt : null,
                    entry.ReservedAttempts, retry ? entry.RetryAt : null);
                windows.Add(window);
                // A Windows manual retry can extend the guard beyond this
                // card. Restore its delay on the card's own deadline too.
                if (retry && entry.AutomaticExpiry is { } due && due != entry.WindowExpiry)
                    windows.Add(window with { Expiry = due });
            }
            return windows;
        }
    }

    // A later reading may extend a confirmed receipt, never a card's
    // lifetime. A null account flushes outstanding guards for all accounts.
    internal bool TrySaveResetGuards(string? account, IReadOnlyList<RateLimitResetCredit>? credits)
    {
        lock (_sync)
        {
            var now = _clock.GetUtcNow();
            if (account is not null && credits is { Count: > 0 } && _attempts is not null)
            {
                foreach (var entry in _attempts)
                {
                    if (!entry.Redeemed || entry.AccountKey != account || entry.ManualAt is not { } at ||
                        now - at >= ResetContext.LeadTime) continue;
                    var context = new ResetContext(account) { ManualAt = at, ManualCredits = credits };
                    var updated = _unsavedGuards.GetValueOrDefault(entry, entry).WithManualWindow(context, at);
                    if (updated != entry) _unsavedGuards[entry] = updated;
                }
            }
            if (!_unsavedGuards.Values.Any(entry => (account is null || entry.AccountKey == account) &&
                    now - entry.WindowExpiry < ResetContext.LeadTime)) return true;
            try
            {
                _ = GetAttempts(saveGuards: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException)
            {
                // Keep the update for the next read, write or clean shutdown.
                return false;
            }
        }
    }

    internal string GetOrCreate(string? creditId, ResetContext context, out bool created)
    {
        lock (_sync)
        {
            var attempts = GetAttempts();
            var now = _clock.GetUtcNow();
            if ((strict || context.AccountKey is not null || context.ManualAt.HasValue || context.AutomaticExpiry.HasValue) &&
                !IsFingerprint(context.AccountKey))
            {
                throw new ResetAccountChangedException();
            }
            if (context.AutomaticExpiry is { } deadline &&
                (string.IsNullOrWhiteSpace(creditId) || deadline <= now || deadline - now > ResetContext.LeadTime ||
                    strict && context.ManualAt.HasValue) ||
                strict && creditId is not null && string.IsNullOrWhiteSpace(creditId))
            {
                throw new InvalidOperationException(NoCreditMessage());
            }
            if (attempts.Exists(attempt => Conflicts(attempt, creditId, context, now)))
            {
                throw new InvalidOperationException(PendingMessage());
            }
            var existing = attempts.Find(entry => !entry.Redeemed && entry.CreditId == creditId &&
                (!strict || entry.AccountKey == context.AccountKey && entry.IsPending(now)));
            created = existing is null;
            if (created)
            {
                if (strict && context.RetryPending)
                    throw new InvalidOperationException(PendingMessage());
                checkLegacy?.Invoke(creditId);
            }
            var pending = existing ?? new Attempt(creditId, Guid.NewGuid().ToString());
            pending = pending with { AccountKey = pending.AccountKey ?? context.AccountKey };
            if (strict || context.AutomaticExpiry.HasValue)
            {
                if (context.AutomaticExpiry is null && context.ManualAt is null)
                    context = context with { ManualAt = now };
                pending = Reserve(pending, context, now);
            }
            pending = pending.WithManualWindow(context, context.ManualAt);
            if (pending != existing)
            {
                Commit([.. attempts.Where(item => item != existing), pending]);
            }
            return pending.IdempotencyKey;
        }
    }

    private Attempt Reserve(Attempt pending, ResetContext context, DateTimeOffset now)
    {
        if (context.AutomaticExpiry is { } deadline)
        {
            // Reserve before handing the key to the writer. A crash during a send
            // must not reset either the delay or the three-submission limit.
            var count = pending.ReservedAttempts + 1;
            return pending with
            {
                AutomaticExpiry = deadline, AutomaticAttempts = count,
                RetryAt = ResetContext.NextRetry(count, now, deadline)
            };
        }

        // The selected credit's lifetime is distinct from a neighbor's overlap
        // window. Count-only requests and undated cards have no inferred expiry.
        var selected = pending.CreditId is null ? null : context.ManualCredits?.FirstOrDefault(
            credit => credit.Id == pending.CreditId && credit.IsCodexRateLimitReset &&
                credit.Status == "available" && credit.GrantedAt <= context.ManualAt);
        var previous = pending.AutomaticExpiry ?? pending.ManualCreditExpiry;
        if (selected is not null && (selected.GrantedAt > now || selected.ExpiresAt <= now ||
            selected.ExpiresAt <= context.ManualAt))
            throw new ResetCreditUnavailableException();
        if ((pending.ManualAt.HasValue || pending.AutomaticExpiry.HasValue) &&
            selected is not null && previous != selected.ExpiresAt)
        {
            throw new InvalidOperationException(NoCreditMessage());
        }
        return pending with
        {
            ManualCreditExpiry = pending.AutomaticExpiry.HasValue ? null : previous ?? selected?.ExpiresAt,
            RetryAt = null
        };
    }

    private bool Conflicts(Attempt pending, string? creditId, ResetContext context, DateTimeOffset now)
    {
        if (pending.AccountKey is not null && context.AccountKey is not null &&
            pending.AccountKey != context.AccountKey)
        {
            // Windows' older store is keyed by credit ID alone.
            return !strict && !pending.Redeemed && pending.CreditId == creditId;
        }
        if (strict && pending.IsPending(now))
        {
            // Only an automatic request may retry automatically. An explicit
            // manual retry permanently disarms further background submissions.
            return pending.CreditId != creditId || context.AutomaticExpiry is { } due &&
                (pending.AutomaticExpiry != due || pending.RetryAt is not { } retry || now < retry);
        }
        if (context.AutomaticExpiry is { } next && (pending.Redeemed || pending.CreditId != creditId))
        {
            if (pending.WindowExpiry is { } previous && ResetContext.Overlaps(previous, next, context.GrantedAt) ||
                pending.ManualAt is { } at && next > at && next - at <= ResetContext.LeadTime &&
                    (context.GrantedAt is null || context.GrantedAt <= at))
            {
                return true;
            }
        }
        if (pending.Redeemed || strict)
        {
            return creditId is not null && pending.CreditId == creditId;
        }
        if (pending.AutomaticExpiry is not { } expiry)
        {
            return context.AutomaticExpiry.HasValue && pending.CreditId is null;
        }
        if (creditId is null)
        {
            return expiry > now;
        }
        return creditId == pending.CreditId && context.AutomaticExpiry is { } requested &&
            (requested != expiry || pending.AutomaticAttempts > 0 && (pending.RetryAt is null || now < pending.RetryAt));
    }

    // A slow failure can outlast the reservation made before the write.
    // Keep the restart deadline in step with the running scheduler.
    internal void DeferRetry(string key, ResetContext context)
    {
        if (context.AutomaticExpiry is not { } expiry) return;
        lock (_sync)
        {
            // GetOrCreate already reserved this key. Record the longer delay
            // before any disk check, including pruning a different account.
            var pending = _attempts?.Find(entry => entry.IdempotencyKey == key && entry.AccountKey == context.AccountKey &&
                entry.AutomaticExpiry == expiry && entry.RetryAt.HasValue);
            if (pending is null) return;
            var retry = ResetContext.NextRetry(pending.AutomaticAttempts, _clock.GetUtcNow(), expiry);
            if (retry is null || retry > pending.RetryAt)
            {
                _unsavedGuards[pending] = pending with { RetryAt = retry };
                _ = GetAttempts(saveGuards: true);
            }
        }
    }

    internal void Complete(string? creditId, ResetContext context, RateLimitResetOutcome outcome)
    {
        if (strict && !Enum.IsDefined(outcome))
            throw new ArgumentOutOfRangeException(nameof(outcome));
        lock (_sync)
        {
            var attempts = GetAttempts();
            var pending = attempts.Find(attempt => !attempt.Redeemed && attempt.CreditId == creditId &&
                (!strict || attempt.AccountKey == context.AccountKey));
            if (pending is null)
            {
                return;
            }
            var updated = attempts.Where(attempt => attempt != pending).ToList();
            if (outcome is RateLimitResetOutcome.Reset or RateLimitResetOutcome.AlreadyRedeemed &&
                (pending.AutomaticExpiry.HasValue || pending.ManualAt.HasValue))
            {
                // Replace the uncertain attempt with its short-lived guard in one write.
                var now = _clock.GetUtcNow();
                updated.Add(pending.WithManualWindow(context, now) with
                {
                    Redeemed = true, RetryAt = null, AutomaticAttempts = strict ? pending.AutomaticAttempts : 0,
                    ManualCreditExpiry = pending.ManualCreditExpiry > now ? pending.ManualCreditExpiry : null
                });
            }
            Commit(updated);
        }
    }

    private List<Attempt> GetAttempts(bool saveGuards = false)
    {
        var attempts = _attempts;
        if (attempts is null || strict)
        {
            var content = read();
            attempts = content is null ? [] : Parse(content, strict);
        }
        var now = _clock.GetUtcNow();
        if (strict)
        {
            // The platform holds an exclusive lease. Never replace a known
            // unresolved request with a new key after a file loss or rollback.
            if (_attempts is { Count: > 0 } && _attempts.Except(attempts)
                    .Any(entry => _unsavedGuards.GetValueOrDefault(entry, entry).Retain(now, strict)))
                throw new InvalidDataException("The pending rate-limit reset attempt file changed unexpectedly.");
            if (attempts.Where(entry => entry.IsPending(now)).GroupBy(entry => entry.AccountKey)
                    .Any(group => group.Count() > 1))
                throw new InvalidDataException("Multiple pending resets for one account.");
        }

        // Any read (including a Mac pending check) can be the first to
        // succeed. Match before Retain drops an aged count-only receipt.
        if (_unmatched.Count > 0)
        {
            foreach (var entry in attempts)
            {
                if (!entry.Redeemed || entry.ManualAt is not { } at) continue;
                var end = _unmatched.Where(item => item.Account == entry.AccountKey &&
                        ResetContext.InWindow(item.GrantedAt, item.Expiry, at))
                    .Max(item => (DateTimeOffset?)item.Expiry);
                if (end > (entry.ManualWindowExpiry ?? at))
                {
                    _unsavedGuards[entry] = entry with { ManualWindowExpiry = end };
                    saveGuards = true;
                }
            }
        }
        // Compare the original records against disk before applying any
        // uncommitted guard, including when the original has just expired.
        var retained = attempts.Select(entry => _unsavedGuards.GetValueOrDefault(entry, entry))
            .Where(entry => entry.Retain(now, strict)).ToList();
        if (saveGuards || retained.Count != attempts.Count)
            Commit(retained);
        else
            _attempts = attempts;
        _unmatched.Clear();
        return retained;
    }

    private void Commit(List<Attempt> attempts)
    {
        write(JsonSerializer.Serialize(attempts));
        _attempts = attempts;
        _unsavedGuards.Clear();
    }

    internal static bool ConflictsWithLegacy(string content, string? creditId) =>
        Parse(content, strict: false).Exists(attempt =>
            creditId is null || attempt.CreditId is null || attempt.CreditId == creditId);

    private static bool IsFingerprint(string? key) => key is { Length: 64 } && key.All(char.IsAsciiHexDigitUpper);

    private static List<Attempt> Parse(string content, bool strict)
    {
        try
        {
            var attempts = JsonSerializer.Deserialize<List<Attempt>>(content, strict ? StrictJson : null) ??
                throw new InvalidDataException("The pending rate-limit reset attempt file is empty.");
            if (attempts.Any(attempt =>
                    attempt is null ||
                    (attempt.CreditId is not null && string.IsNullOrWhiteSpace(attempt.CreditId)) ||
                    string.IsNullOrWhiteSpace(attempt.IdempotencyKey) ||
                    (attempt.AccountKey is not null && !IsFingerprint(attempt.AccountKey)) ||
                    (attempt.Redeemed && (attempt.AccountKey is null ||
                        (attempt.AutomaticExpiry is null && attempt.ManualAt is null))) ||
                    (attempt.ManualAt.HasValue && attempt.AccountKey is null) ||
                    (attempt.ManualWindowExpiry is { } end && (attempt.ManualAt is not { } at ||
                        end <= at || end - at > ResetContext.LeadTime)) ||
                    (attempt.AutomaticExpiry is not null &&
                        (attempt.CreditId is null || !IsFingerprint(attempt.AccountKey))) ||
                    !attempt.ValidReservation(strict)) ||
                (strict
                    ? attempts.GroupBy(attempt => attempt.IdempotencyKey).Any(group => group.Count() > 1)
                    : attempts.Where(attempt => !attempt.Redeemed).GroupBy(attempt => attempt.CreditId)
                        .Any(group => group.Count() > 1)))
            {
                throw new InvalidDataException("The pending rate-limit reset attempt file is invalid.");
            }
            return attempts;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The pending rate-limit reset attempt file is invalid.", ex);
        }
    }

    private sealed record Attempt(
        string? CreditId,
        string IdempotencyKey,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AccountKey = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? AutomaticExpiry = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Redeemed = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ManualAt = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ManualWindowExpiry = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ManualCreditExpiry = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int AutomaticAttempts = 0,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RetryAt = null)
    {
        internal DateTimeOffset? WindowExpiry => AutomaticExpiry > ManualWindowExpiry
            ? AutomaticExpiry : ManualWindowExpiry ?? AutomaticExpiry;

        internal bool IsPending(DateTimeOffset now) =>
            !Redeemed && !((AutomaticExpiry ?? ManualCreditExpiry) <= now);

        // Expiry releases a pending card without declaring it redeemed. Keep
        // its guard until the last possible overlapping minute has ended.
        internal bool Retain(DateTimeOffset now, bool strict) =>
            // A stale reply after restart can still list the exact used card.
            // Its own deadline must not close a different card's future window.
            (strict ? IsPending(now) || ManualCreditExpiry > now : !Redeemed) ||
            now - (WindowExpiry ?? ManualAt) < ResetContext.LeadTime;

        // A legacy Windows automatic key proves one reservation. Its send
        // time is unknown, so keep the old first eligible retry time.
        internal int ReservedAttempts => !Redeemed && AutomaticExpiry.HasValue && AutomaticAttempts == 0
            ? 1 : AutomaticAttempts;

        internal bool ValidReservation(bool strict) =>
            AutomaticAttempts is >= 0 and <= 3 && (AutomaticAttempts == 0 || AutomaticExpiry.HasValue) &&
            (RetryAt is null || !Redeemed && (!strict || ManualAt is null) && AutomaticAttempts is 1 or 2 &&
                RetryAt < AutomaticExpiry && AutomaticExpiry - RetryAt < ResetContext.LeadTime) &&
            (!strict || AccountKey is not null && Guid.TryParseExact(IdempotencyKey, "D", out var key) && key != Guid.Empty &&
                (AutomaticExpiry.HasValue ? AutomaticAttempts > 0 : ManualAt.HasValue) &&
                (ManualCreditExpiry is null || CreditId is not null && AutomaticExpiry is null && ManualCreditExpiry > ManualAt));

        internal Attempt WithManualWindow(ResetContext context, DateTimeOffset? at)
        {
            if (context.ManualAt is null || at is null) return this;
            var end = context.ManualWindowAt(at.Value);
            if (ManualWindowExpiry is { } prior && !(end > prior) && at - prior < ResetContext.LeadTime)
            {
                return this;
            }
            return this with { ManualAt = at, ManualWindowExpiry = end };
        }
    }
}
