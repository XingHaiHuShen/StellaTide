using StellaTide.Domain;

namespace StellaTide.Application;

public sealed class UsageMonitor : IAsyncDisposable
{
    private static readonly string[] TransientErrors = ["timed out", "timeout", "error sending request", "connection", "app-server stopped", "app-server exited", "503", "502"];
    private readonly IUsageProvider _provider;
    private readonly TimeSpan _refreshInterval;
    private readonly TimeSpan _requestTimeout;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Lock _lifetimeLock = new();
    private Task? _periodicRefreshTask;
    private int _outstandingRefreshes;
    private TaskCompletionSource? _drained;
    private Task? _disposeTask;

    public UsageMonitor(
        IUsageProvider provider,
        TimeSpan? refreshInterval = null,
        TimeSpan? requestTimeout = null)
    {
        _provider = provider;
        _refreshInterval = refreshInterval ?? TimeSpan.FromMinutes(2);
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(20);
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

    private async Task RefreshCoreAsync(bool waitForCurrent, CancellationToken cancellationToken)
    {
        // Include queued post-redemption reads as well as the current gate owner.
        lock (_lifetimeLock)
        {
            if (_lifetime.IsCancellationRequested)
            {
                return;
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
                await RefreshWithGateHeldAsync(request.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Shutdown cancels queued reads without reporting an outage.
        }
        finally
        {
            if (entered)
            {
                _refreshGate.Release();
            }

            lock (_lifetimeLock)
            {
                if (--_outstandingRefreshes == 0)
                {
                    _drained?.TrySetResult();
                }
            }
        }
    }

    private async Task RefreshWithGateHeldAsync(CancellationToken cancellationToken)
    {
        try
        {
            NotifyIfRunning(() => RefreshStarted?.Invoke());
            UsageSnapshot snapshot;
            for (var attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_requestTimeout);
                try
                {
                    snapshot = await _provider.ReadUsageAsync(timeout.Token).ConfigureAwait(false);
                    if (attempt > 0 && !_lifetime.IsCancellationRequested)
                    {
                        DiagnosticMessage?.Invoke(this, $"Usage refresh recovered on attempt {attempt + 1}.");
                    }

                    break;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                    (attempt == 0 && IsTransient(ex) ||
                     attempt == 1 && UsageTextFormatter.IsRateLimitConnectionError(ex.Message)))
                {
                    DiagnosticMessage?.Invoke(this, "Usage refresh temporarily failed; retrying.");
                    var delay = TimeSpan.FromSeconds(attempt == 0 ? 1 : 3);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
            NotifyIfRunning(() => SnapshotUpdated?.Invoke(snapshot));
        }
        catch (Exception) when (_lifetime.IsCancellationRequested)
        {
            // A provider may throw a transport error while cancelling a pending read.
        }
        catch (OperationCanceledException)
        {
            DiagnosticMessage?.Invoke(this, "Usage refresh timed out; retaining the last successful reading.");
            NotifyIfRunning(() => RefreshFailed?.Invoke(new UsageRefreshError("Error_ResponseTimeout")));
        }
        catch (Exception ex)
        {
            var error = UsageTextFormatter.DescribeError(ex.Message);
            DiagnosticMessage?.Invoke(this, $"Usage refresh failed ({error.ResourceKey}, {ex.GetType().Name}).");
            NotifyIfRunning(() => RefreshFailed?.Invoke(error));
        }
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

    private void ProviderOnRateLimitsChanged(object? sender, EventArgs e) =>
        _ = RefreshAsync();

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
