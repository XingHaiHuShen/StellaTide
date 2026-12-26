using StellaTide.Domain;

namespace StellaTide.Application;

public sealed class RateLimitResetUseCase
{
    private readonly IRateLimitResetConsumer _consumer;
    private readonly UsageMonitor _usageMonitor;
    private readonly TimeSpan _requestTimeout;
    private int _busy;

    internal event Action? AvailabilityChanged;
    internal event Action<string?, ResetContext>? CreditRedeemed;
    internal bool IsBusy => Volatile.Read(ref _busy) != 0;
    internal IReadOnlyList<ResetWindow> RestoreWindows() => _consumer.RestoreWindows();
    internal bool CanSchedule(string account, string creditId, DateTimeOffset expiry) =>
        _consumer.CanSchedule(account, creditId, expiry);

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
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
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
                    if (fresh.ResetLimits.ResetCredits is not { AvailableCount: > 0 } credits ||
                        (creditId is not null && credits.Credits?.Any(credit =>
                            credit.Id == creditId && string.Equals(credit.Status, "available", StringComparison.OrdinalIgnoreCase) &&
                            credit.GrantedAt <= fresh.FetchedAt && (credit.ExpiresAt is null || credit.ExpiresAt > fresh.FetchedAt) &&
                            (context.SelectedCredit is null || credit == context.SelectedCredit)) != true) ||
                        (fresh.ResetSource is not null && creditId is null && credits.Credits is not null && !context.RetryPending))
                        return new RateLimitResetUseResult(RateLimitResetUseStatus.NoCredit);
                    context = context with { ManualAt = fresh.FetchedAt, ManualCredits = credits.Credits };
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_requestTimeout);
                void CheckWrite()
                {
                    VerifyBeforeSend();
                    context.BeforeSend?.Invoke();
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
}
