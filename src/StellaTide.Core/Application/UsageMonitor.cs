using StellaTide.Domain;

namespace StellaTide.Application;

public sealed class UsageMonitor : IAsyncDisposable
{
    private static readonly string[] TransientErrors = ["timed out", "timeout", "error sending request", "connection", "app-server stopped", "app-server exited", "503", "502"];
    private readonly IUsageProvider _provider;
    private readonly TimeSpan _refreshInterval;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeProvider _clock;
    private readonly ITimer _resetTimer;
    private readonly SortedSet<DateTimeOffset> _resetChecks = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Lock _lifetimeLock = new();
    private Task? _periodicRefreshTask;
    private int _outstandingRefreshes;
    private TaskCompletionSource? _drained;
    private Task? _disposeTask;
    // Reference identity distinguishes a sign-out and return to the same account.
    private sealed record AccountState(string? Key, bool Pending = false);
    private volatile AccountState? _account;
    private volatile UsageRateLimits? _currentResetLimits;

    internal string? AccountKey => _account?.Key;
    internal UsageRateLimits? CurrentResetLimits => _currentResetLimits;
    internal bool IsAccountPending => _account?.Pending == true;
    internal object? AccountGeneration => _account;
    internal event Action? AccountChanged;

    public UsageMonitor(
        IUsageProvider provider,
        TimeSpan? refreshInterval = null,
        TimeSpan? requestTimeout = null,
        TimeProvider? clock = null)
    {
        _provider = provider;
        _refreshInterval = refreshInterval ?? TimeSpan.FromMinutes(2);
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(20);
        _clock = clock ?? TimeProvider.System;
        _resetTimer = _clock.CreateTimer(
            state => _ = RefreshCoreAsync(false, CancellationToken.None, resetOnly: true),
            null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public event Action? RefreshStarted;

    public event Action<UsageSnapshot>? SnapshotUpdated;

    internal event Action<UsageRefreshError>? RefreshFailed;

    public event EventHandler<string>? DiagnosticMessage;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_lifetimeLock)
        {
            if (_periodicRefreshTask is not null || _lifetime.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }

            _provider.DiagnosticMessage += ProviderOnDiagnosticMessage;
            _provider.RateLimitsChanged += ProviderOnRateLimitsChanged;
            _periodicRefreshTask = RunPeriodicRefreshAsync(_lifetime.Token);
        }

        return RefreshAsync(cancellationToken);
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default) =>
        RefreshCoreAsync(waitForCurrent: false, cancellationToken);

    public Task RefreshAfterCurrentAsync(CancellationToken cancellationToken = default) =>
        RefreshCoreAsync(waitForCurrent: true, cancellationToken);

    internal IResetSession? CreateResetSession() => (_provider as IResetSessionProvider)?.CreateResetSession();

    // A reset must use the result of this specific read, never a cached snapshot on failure.
    internal Task<UsageSnapshot?> ReadForResetAsync(IResetSession? session, CancellationToken cancellationToken) =>
        RefreshCoreAsync(waitForCurrent: true, cancellationToken, preflight: true, session: session);

    private async Task<UsageSnapshot?> RefreshCoreAsync(
        bool waitForCurrent, CancellationToken cancellationToken, bool resetOnly = false, bool preflight = false,
        AccountState? pendingAccount = null, IResetSession? session = null)
    {
        // Include queued post-redemption reads as well as the current gate owner.
        lock (_lifetimeLock)
        {
            if (_lifetime.IsCancellationRequested)
            {
                return null;
            }

            _outstandingRefreshes++;
        }

        var entered = false;
        try
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            entered = await _refreshGate.WaitAsync(waitForCurrent ? Timeout.Infinite : 0, request.Token)
                .ConfigureAwait(false);
            if (entered && !_lifetime.IsCancellationRequested)
            {
                var account = _account;
                if (pendingAccount is not null && !ReferenceEquals(pendingAccount, account))
                {
                    return null;
                }
                // A notification or manual refresh may already have handled this deadline.
                var now = _clock.GetUtcNow();
                if (resetOnly && (_resetChecks.Count == 0 || _resetChecks.Min > now))
                {
                    return null;
                }
                _resetChecks.RemoveWhere(check => check <= now);
                return await RefreshWithGateHeldAsync(account, preflight, session, request.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Shutdown cancels queued reads without reporting an outage.
        }
        finally
        {
            lock (_lifetimeLock)
            {
                if (entered)
                {
                    if (_periodicRefreshTask is not null && !_lifetime.IsCancellationRequested)
                    {
                        ArmResetTimer();
                    }
                    _refreshGate.Release();
                }
                if (--_outstandingRefreshes == 0)
                {
                    _drained?.TrySetResult();
                }
            }
        }
        return null;
    }

    private void ArmResetTimer()
    {
        var delay = Timeout.InfiniteTimeSpan;
        if (_resetChecks.Count > 0)
        {
            var remaining = _resetChecks.Min - _clock.GetUtcNow();
            delay = TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, uint.MaxValue - 1d));
        }
        _resetTimer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    // A slow request started before a reset can still return the previous window.
    // Anchor all checks to the server deadline, never to the most recent response.
    private void PlanResetChecks(UsageSnapshot snapshot, DateTimeOffset requestedAt)
    {
        _resetChecks.Clear();
        ReadOnlySpan<int> offsets = [0, 5, 20];
        foreach (var window in snapshot.GeneralWindows)
        {
            if (window.ResetsAt is not { } reset)
            {
                continue;
            }
            foreach (var seconds in offsets)
            {
                var offset = TimeSpan.FromSeconds(seconds);
                if (reset - requestedAt > -offset && DateTimeOffset.MaxValue - reset >= offset)
                {
                    _resetChecks.Add(reset + offset);
                }
            }
        }
    }

    private async Task<UsageSnapshot?> RefreshWithGateHeldAsync(
        AccountState? account, bool preflight, IResetSession? session, CancellationToken cancellationToken)
    {
        try
        {
            if (!preflight)
            {
                NotifyIfRunning(() => RefreshStarted?.Invoke());
            }
            UsageSnapshot snapshot;
            DateTimeOffset requestedAt;
            for (var attempt = 0; ; attempt++)
            {
                if (!ReferenceEquals(account, _account))
                {
                    return null;
                }
                cancellationToken.ThrowIfCancellationRequested();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_requestTimeout);
                try
                {
                    requestedAt = _clock.GetUtcNow();
                    snapshot = await (session?.ReadUsageAsync(timeout.Token) ?? _provider.ReadUsageAsync(timeout.Token))
                        .ConfigureAwait(false);
                    if (attempt > 0 && !_lifetime.IsCancellationRequested && ReferenceEquals(account, _account))
                    {
                        DiagnosticMessage?.Invoke(this, $"Usage refresh recovered on attempt {attempt + 1}.");
                    }

                    break;
                }
                catch (Exception ex) when (session is not { CanRetryRead: false } &&
                    ReferenceEquals(account, _account) && !cancellationToken.IsCancellationRequested &&
                    (attempt == 0 && IsTransient(ex) ||
                     attempt == 1 && UsageTextFormatter.IsRateLimitConnectionError(ex.Message)))
                {
                    DiagnosticMessage?.Invoke(this, "Usage refresh temporarily failed; retrying.");
                    var delay = TimeSpan.FromSeconds(attempt == 0 ? 1 : 3);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
            var published = false;
            NotifyIfRunning(() =>
            {
                // An account notification can arrive after the provider parsed
                // its reply. The notification already queued an independent read.
                if (!ReferenceEquals(account, _account))
                {
                    return;
                }
                PlanResetChecks(snapshot, requestedAt);
                _currentResetLimits = snapshot.ResetLimits;
                var key = snapshot.RateLimits.AccountKey;
                if (account is null || account.Pending || account.Key != key)
                {
                    _account = new AccountState(key);
                    if (account is not null)
                    {
                        AccountChanged?.Invoke();
                    }
                }
                published = true;
                SnapshotUpdated?.Invoke(snapshot);
            });
            return published ? snapshot : null;
        }
        catch (OperationCanceledException) when (preflight && cancellationToken.IsCancellationRequested)
        {
            // A caller cancelling a pending reset is not a quota outage.
        }
        catch (Exception) when (_lifetime.IsCancellationRequested || !ReferenceEquals(account, _account))
        {
            // A read superseded by shutdown or an account change cannot
            // report an outage for the current account.
        }
        catch (Exception ex)
        {
            var error = ex switch
            {
                OperationCanceledException => new UsageRefreshError("Error_ResponseTimeout"),
                UsageSignInRequiredException => new UsageRefreshError("Error_LoginRequired"),
                _ => UsageTextFormatter.DescribeError(ex.Message)
            };
            DiagnosticMessage?.Invoke(this, ex is OperationCanceledException
                ? "Usage refresh timed out; retaining the last successful reading."
                : $"Usage refresh failed ({error.ResourceKey}, {ex.GetType().Name}).");
            NotifyIfRunning(() =>
            {
                if (ReferenceEquals(account, _account))
                {
                    _currentResetLimits = null;
                    if (ex is UsageSignInRequiredException && account?.Pending != true)
                    {
                        // Wait for the next normal read. Retrying a known
                        // sign-out as a notification would create a read loop.
                        _account = new AccountState(null, Pending: true);
                        AccountChanged?.Invoke();
                    }
                    RefreshFailed?.Invoke(error);
                }
            });
        }
        return null;
    }

    private void NotifyIfRunning(Action notify)
    {
        lock (_lifetimeLock)
        {
            if (!_lifetime.IsCancellationRequested)
            {
                notify();
            }
        }
    }

    private static bool IsTransient(Exception ex) => ex is OperationCanceledException or System.IO.IOException ||
        TransientErrors
            .Any(value => ex.Message.Contains(value, StringComparison.OrdinalIgnoreCase));

    private void ProviderOnDiagnosticMessage(object? sender, string message) =>
        NotifyIfRunning(() => DiagnosticMessage?.Invoke(this, message));

    private void ProviderOnRateLimitsChanged(object? sender, EventArgs e)
    {
        if (e is UsageAccountChangedEventArgs change)
        {
            var pending = new AccountState(null, Pending: true);
            NotifyIfRunning(() =>
            {
                _currentResetLimits = null;
                _account = pending;
                change.RefreshQueued = true;
                AccountChanged?.Invoke();
            });
            _ = RefreshCoreAsync(true, CancellationToken.None, pendingAccount: pending);
            return;
        }
        _ = RefreshAsync();
    }

    private async Task RunPeriodicRefreshAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_refreshInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await RefreshAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifetimeLock)
        {
            if (_disposeTask is null)
            {
                if (_outstandingRefreshes > 0)
                {
                    _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                _disposeTask = DisposeCoreAsync();
            }

            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        // CancelAsync marks the lifetime cancelled synchronously, before any provider teardown.
        var cancellation = _lifetime.CancelAsync();
        _provider.RateLimitsChanged -= ProviderOnRateLimitsChanged;
        _provider.DiagnosticMessage -= ProviderOnDiagnosticMessage;
        try
        {
            await cancellation.ConfigureAwait(false);
            await _resetTimer.DisposeAsync().ConfigureAwait(false);
            if (_periodicRefreshTask is not null)
            {
                await _periodicRefreshTask.ConfigureAwait(false);
            }
        }
        finally
        {
            if (_drained is not null)
            {
                await _drained.Task.ConfigureAwait(false);
            }

            _refreshGate.Dispose();
            _lifetime.Dispose();
            await _provider.DisposeAsync().ConfigureAwait(false);
        }
    }
}
