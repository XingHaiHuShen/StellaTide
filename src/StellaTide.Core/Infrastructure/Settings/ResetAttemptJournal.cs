using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using StellaTide.Application;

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
    private List<Attempt>? _attempts;

    internal Func<string> PendingMessage { private get; init; } = () => "A reset is already pending.";
    internal Func<string> NoCreditMessage { private get; init; } = () => "The credit is unavailable.";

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

    internal IReadOnlyList<ResetWindow> RestoreWindows()
    {
        lock (_sync)
        {
            try
            {
                var attempts = GetAttempts();
                var now = _clock.GetUtcNow();
                return attempts.Where(entry => entry.Redeemed || now - entry.WindowExpiry < ResetContext.LeadTime)
                    .Select(entry =>
                    {
                        var retry = !entry.Redeemed && (!strict || entry.RetryAt.HasValue && entry.IsPending(now));
                        return new ResetWindow(entry.AccountKey!, entry.WindowExpiry,
                            retry ? entry.CreditId : null, entry.Redeemed || strict ? entry.ManualAt : null,
                            entry.AutomaticAttempts, retry ? entry.RetryAt : null);
                    }).ToArray();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException)
            {
                // A damaged file must not prevent startup. Both GetPending and
                // GetOrCreate still require valid storage before a request.
                return [];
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
            pending = pending with
            {
                AccountKey = pending.AccountKey ?? context.AccountKey,
                AutomaticExpiry = pending.AutomaticExpiry ?? context.AutomaticExpiry
            };
            if (strict)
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
            var count = pending.AutomaticAttempts + 1;
            var delay = TimeSpan.FromSeconds(count == 1 ? 5 : 20);
            return pending with
            {
                AutomaticAttempts = count,
                RetryAt = count < 3 && delay < deadline - now ? now + delay : null
            };
        }

        // The selected credit's lifetime is distinct from a neighbor's overlap
        // window. Count-only requests and undated cards have no inferred expiry.
        var selected = pending.CreditId is null ? null : context.ManualCredits?.FirstOrDefault(
            credit => credit.Id == pending.CreditId && credit.IsCodexRateLimitReset &&
                credit.Status == "available" && credit.GrantedAt <= context.ManualAt);
        var previous = pending.AutomaticExpiry ?? pending.ManualCreditExpiry;
        if (selected?.ExpiresAt is { } expiry && (expiry <= now || expiry <= context.ManualAt) ||
            (pending.ManualAt.HasValue || pending.AutomaticExpiry.HasValue) &&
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
        return creditId == pending.CreditId && context.AutomaticExpiry is { } requested && requested != expiry;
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
                    Redeemed = true, RetryAt = null,
                    ManualCreditExpiry = pending.ManualCreditExpiry > now ? pending.ManualCreditExpiry : null
                });
            }
            Commit(updated);
        }
    }

    private List<Attempt> GetAttempts()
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
            if (_attempts is { Count: > 0 } && _attempts.Except(attempts).Any(entry => entry.Retain(now, strict)))
                throw new InvalidDataException("The pending rate-limit reset attempt file changed unexpectedly.");
            if (attempts.Where(entry => entry.IsPending(now)).GroupBy(entry => entry.AccountKey)
                    .Any(group => group.Count() > 1))
                throw new InvalidDataException("Multiple pending resets for one account.");
        }

        var retained = attempts.Where(entry => entry.Retain(now, strict)).ToList();
        if (retained.Count != attempts.Count)
            Commit(retained);
        else
            _attempts = attempts;
        return retained;
    }

    private void Commit(List<Attempt> attempts)
    {
        write(JsonSerializer.Serialize(attempts));
        _attempts = attempts;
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
                    strict && !attempt.ValidReservation()) ||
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

        internal bool ValidReservation() =>
            AccountKey is not null && Guid.TryParseExact(IdempotencyKey, "D", out var key) && key != Guid.Empty &&
            (AutomaticExpiry.HasValue ? AutomaticAttempts is >= 1 and <= 3 : AutomaticAttempts == 0 && ManualAt.HasValue) &&
            (ManualCreditExpiry is null || CreditId is not null && AutomaticExpiry is null && ManualCreditExpiry > ManualAt) &&
            (RetryAt is null || !Redeemed && ManualAt is null && AutomaticAttempts is 1 or 2 &&
                RetryAt < AutomaticExpiry && AutomaticExpiry - RetryAt < ResetContext.LeadTime);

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
