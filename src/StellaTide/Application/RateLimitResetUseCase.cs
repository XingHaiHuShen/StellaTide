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
        ResetContext context, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return null;
        }

        try
        {
            AvailabilityChanged?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (confirm is not null && !await confirm(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (context.AccountKey is not null && context.AccountKey != _usageMonitor.AccountKey)
            {
                return new RateLimitResetUseResult(RateLimitResetUseStatus.NoCredit);
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
            timeout.CancelAfter(_requestTimeout);
            var outcome = await _consumer.ConsumeAsync(creditId, context, timeout.Token)
                .ConfigureAwait(false);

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
