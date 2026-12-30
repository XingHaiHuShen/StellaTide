using StellaTide.Domain;

namespace StellaTide.Application;

internal sealed class ResetCreditUnavailableException : Exception;

public sealed class RateLimitResetUseCase
{
    private readonly IRateLimitResetConsumer _consumer;
    private readonly UsageMonitor _usageMonitor;
    private readonly TimeSpan _requestTimeout;
    private int _busy;
    private volatile bool _sourcePaused;
    // Both transports preserve cancellation, but can wrap ordinary errors.
    private sealed class SourcePausedException : OperationCanceledException;

    internal event Action? AvailabilityChanged;
    internal event Action<string?, ResetContext>? CreditRedeemed;
    internal bool IsBusy => _sourcePaused || Volatile.Read(ref _busy) != 0;

    // Confirmation precedes a durable settings write. Close the shared manual
    // and automatic send gate before that write can block. A failed save keeps
    // the original run and re-evaluates its deadline without minting a new key.
    internal bool TryDisableSource(Func<bool> save)
    {
        var saved = false;
        _sourcePaused = true;
        try
        {
            AvailabilityChanged?.Invoke();
            saved = save();
            return saved;
        }
        finally
        {
            if (!saved)
            {
                _sourcePaused = false;
                AvailabilityChanged?.Invoke();
            }
        }
    }

    internal IReadOnlyList<ResetWindow>? RestoreWindows(UsageRateLimits? reading)
    {
        try { return _consumer.RestoreWindows(reading); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            // An unreadable journal must not stop startup or look like an empty one.
            return null;
        }
    }

    internal bool CanSchedule(string account, string creditId, DateTimeOffset expiry) =>
        _consumer.CanSchedule(account, creditId, expiry);
    internal bool TrySaveResetGuards(string? account = null, IReadOnlyList<RateLimitResetCredit>? credits = null) =>
        _consumer.TrySaveResetGuards(account, credits);

    public RateLimitResetUseCase(
        IRateLimitResetConsumer consumer,
        UsageMonitor usageMonitor,
        TimeSpan? requestTimeout = null)
    {
        _consumer = consumer;
        _usageMonitor = usageMonitor;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(12);
    }

    public async Task<RateLimitResetUseResult> UseAsync(
        string? creditId,
        CancellationToken cancellationToken = default) =>
        await TryUseAsync(creditId, null, cancellationToken).ConfigureAwait(false)
            ?? new RateLimitResetUseResult(RateLimitResetUseStatus.Failed);

    // Reserve the same slot for a manual confirmation dialog and an automatic
    // preflight. A cancelled dialog or a busy slot must never issue a request.
    internal Task<RateLimitResetUseResult?> TryUseAsync(
        string? creditId,
        Func<CancellationToken, Task<bool>>? confirm,
        CancellationToken cancellationToken = default) =>
        TryUseAsync(creditId, confirm, new ResetContext(_usageMonitor.AccountKey), cancellationToken);

    internal async Task<RateLimitResetUseResult?> TryUseAsync(
        string? creditId, Func<CancellationToken, Task<bool>>? confirm,
        ResetContext context, CancellationToken cancellationToken,
        Func<UsageSnapshot?, bool>? validateAutomatic = null)
    {
        if (_sourcePaused || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return null;
        }

        try
        {
            var generation = context.AccountGeneration ?? _usageMonitor.AccountGeneration;
            AvailabilityChanged?.Invoke();
            var account = context.AccountKey;
            void VerifyBeforeSend()
            {
                if (_sourcePaused) throw new SourcePausedException();
                // CancelAsync marks the original token before cancellation reaches
                // its linked timeout. Recheck both after persisting the request.
                cancellationToken.ThrowIfCancellationRequested();
                if (account is null || account != _usageMonitor.AccountKey ||
                    !ReferenceEquals(generation, _usageMonitor.AccountGeneration))
                {
                    throw new ResetAccountChangedException();
                }
            }
            VerifyBeforeSend();
            var offered = context.SelectedCredit;
            if (offered is null && creditId is not null && !context.AutomaticExpiry.HasValue)
                offered = _usageMonitor.CurrentResetLimits?.ResetCredits?.Credits?.FirstOrDefault(c => c.Id == creditId);
            if (confirm is not null && !await confirm(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }
            VerifyBeforeSend();
            RateLimitResetOutcome outcome;
            // Only the operation which performed this read can send on its
            // connection. Close it even on cancellation or a rejected card.
            await using (var session = _usageMonitor.CreateResetSession())
            {
                var fresh = await _usageMonitor.ReadForResetAsync(session, cancellationToken).ConfigureAwait(false);
                VerifyBeforeSend();
                if (context.AutomaticExpiry.HasValue)
                {
                    if (validateAutomatic?.Invoke(fresh) != true) return null;
                }
                else
                {
                    if (fresh is null || fresh.ResetLimits.AccountKey != account)
                        return new RateLimitResetUseResult(RateLimitResetUseStatus.AccountUnverified);
                    if (!TryConfirmCard(fresh, creditId, offered, context.RetryPending, out var selected))
                        return new RateLimitResetUseResult(RateLimitResetUseStatus.NoCredit);
                    context = context with
                    {
                        ManualAt = fresh.FetchedAt, ManualCredits = fresh.ResetLimits.ResetCredits?.Credits,
                        SelectedCredit = selected
                    };
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_requestTimeout);
                void CheckWrite()
                {
                    VerifyBeforeSend();
                    // A newer reading can invalidate the preflight while the request
                    // key is saved, even if the account itself did not change.
                    if (context.ManualAt.HasValue && (fresh is null || !_usageMonitor.IsCurrentForManualReset(fresh.ResetLimits)))
                        throw new ResetCreditUnavailableException();
                    context.BeforeSend?.Invoke();
                    // An automatic validation can itself wait on the scheduler.
                    VerifyBeforeSend();
                }
                outcome = await _consumer.ConsumeAsync(creditId, context with { Session = session, BeforeSend = CheckWrite },
                    timeout.Token).ConfigureAwait(false);
            }

            if (outcome is RateLimitResetOutcome.Reset or RateLimitResetOutcome.AlreadyRedeemed)
            {
                CreditRedeemed?.Invoke(creditId, context);
            }
            await _usageMonitor.RefreshAfterCurrentAsync(cancellationToken)
                .ConfigureAwait(false);
            return new RateLimitResetUseResult(outcome switch
            {
                RateLimitResetOutcome.Reset => RateLimitResetUseStatus.Reset,
                RateLimitResetOutcome.AlreadyRedeemed => RateLimitResetUseStatus.AlreadyRedeemed,
                RateLimitResetOutcome.NothingToReset => RateLimitResetUseStatus.NothingToReset,
                RateLimitResetOutcome.NoCredit => RateLimitResetUseStatus.NoCredit,
                _ => throw new InvalidOperationException(
                    $"Unknown rate-limit reset outcome: {outcome}.")
            });
        }
        catch (SourcePausedException)
        {
            return null;
        }
        catch (ResetCreditUnavailableException)
        {
            return new RateLimitResetUseResult(RateLimitResetUseStatus.NoCredit);
        }
        catch (ResetAccountChangedException)
        {
            return new RateLimitResetUseResult(RateLimitResetUseStatus.AccountUnverified);
        }
        catch (OperationCanceledException)
        {
            return new RateLimitResetUseResult(RateLimitResetUseStatus.TimedOut);
        }
        catch (Exception ex)
        {
            return new RateLimitResetUseResult(
                RateLimitResetUseStatus.Failed,
                ex.Message);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
            AvailabilityChanged?.Invoke();
        }
    }

    private static bool TryConfirmCard(UsageSnapshot fresh, string? creditId, RateLimitResetCredit? offered,
        bool retryPending, out RateLimitResetCredit? selected)
    {
        selected = null;
        if (fresh.ResetLimits.ResetCredits is not { AvailableCount: > 0 } credits ||
            !ResetCreditSelection.HasGeneralWindow(fresh.ResetLimits, fresh.FetchedAt)) return false;
        // Repeating a pending count-only request uses its original key even
        // if a later response has started listing individual cards.
        if (creditId is null) return offered is null && (fresh.CanUseNextReset || retryPending);

        selected = credits.Credits?.FirstOrDefault(card => card.Id == creditId);
        return selected is not null && string.Equals(selected.Status, "available", StringComparison.OrdinalIgnoreCase) &&
            selected.GrantedAt <= fresh.FetchedAt && !(selected.ExpiresAt <= fresh.FetchedAt) &&
            (offered is null || selected == offered);
    }
}
