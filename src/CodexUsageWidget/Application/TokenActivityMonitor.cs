using CodexUsageWidget.Domain;

namespace CodexUsageWidget.Application;

public sealed class TokenActivityMonitor : IAsyncDisposable
{
    private static readonly TimeSpan LocalRefreshInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AccountRefreshInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AccountRetryInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AccountRequestTimeout = TimeSpan.FromSeconds(8);

    private readonly Func<CancellationToken, Task<TokenActivitySummary?>> _readAccount;
    private readonly Func<DateOnly, DateOnly, CancellationToken, IReadOnlyList<DailyTokenUsage>> _readLocal;
    private readonly TimeProvider _clock;
    private readonly object _stateLock = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _localWake = new(0, 1);
    private readonly SemaphoreSlim _accountWake = new(0, 1);
    private Task? _runTask;
    private TokenActivitySummary? _account;
    private IReadOnlyList<DailyTokenUsage> _local = [];
    private TokenActivitySummary? _published;
    private volatile bool _enabled;
    private bool _disposed;

    internal TokenActivityMonitor(
        Func<CancellationToken, Task<TokenActivitySummary?>> readAccount,
        Func<DateOnly, DateOnly, CancellationToken, IReadOnlyList<DailyTokenUsage>> readLocal,
        TimeProvider? clock = null)
    {
        _readAccount = readAccount;
        _readLocal = readLocal;
        _clock = clock ?? TimeProvider.System;
    }

    public event Action<TokenActivitySummary?>? Updated;
    public event EventHandler<string>? DiagnosticMessage;

    public void SetEnabled(bool enabled)
    {
        lock (_stateLock)
        {
            if (_disposed || _enabled == enabled)
            {
                return;
            }

            _enabled = enabled;
            if (_runTask is null)
            {
                var stopping = _lifetime.Token;
                _runTask = Task.WhenAll(
                    Task.Run(() => RunLocalAsync(stopping)),
                    Task.Run(() => RunAccountAsync(stopping)));
                return;
            }

            Wake(_localWake);
            Wake(_accountWake);
        }
    }

    public void RequestRefresh()
    {
        lock (_stateLock)
        {
            if (_disposed || !_enabled)
            {
                return;
            }

            Wake(_localWake);
            Wake(_accountWake);
        }
    }

    private static void Wake(SemaphoreSlim wake)
    {
        if (wake.CurrentCount == 0)
        {
            wake.Release();
        }
    }

    private async Task RunLocalAsync(CancellationToken stopping)
    {
        var localReadFailed = false;
        while (!stopping.IsCancellationRequested)
        {
            if (!_enabled)
            {
                await _localWake.WaitAsync(stopping).ConfigureAwait(false);
                continue;
            }

            var today = Today;
            IReadOnlyList<DailyTokenUsage> local;
            try
            {
                local = _readLocal(today.AddDays(1 - TokenActivitySummary.HistoryDays), today, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!localReadFailed)
                {
                    DiagnosticMessage?.Invoke(this, $"Local token statistics are temporarily unavailable ({ex.GetType().Name}).");
                }

                localReadFailed = true;
                await _localWake.WaitAsync(LocalRefreshInterval, stopping).ConfigureAwait(false);
                continue;
            }

            localReadFailed = false;
            lock (_stateLock)
            {
                _local = local;
                Publish();
            }

            await _localWake.WaitAsync(LocalRefreshInterval, stopping).ConfigureAwait(false);
        }
    }

    private async Task RunAccountAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            if (!_enabled)
            {
                await _accountWake.WaitAsync(stopping).ConfigureAwait(false);
                continue;
            }

            var delay = AccountRetryInterval;
            TokenActivitySummary? account = null;
            try
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                request.CancelAfter(AccountRequestTimeout);
                account = await _readAccount(request.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                DiagnosticMessage?.Invoke(this, $"Account token statistics request failed ({ex.GetType().Name}).");
            }

            if (account is not null)
            {
                delay = AccountRefreshInterval;
                lock (_stateLock)
                {
                    _account = account;
                    Publish();
                }
            }

            await _accountWake.WaitAsync(delay, stopping).ConfigureAwait(false);
        }
    }

    private DateOnly Today => DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);

    // Both workers enqueue notifications in the order that merged snapshots are produced.
    private void Publish()
    {
        if (_disposed)
        {
            return;
        }

        var next = TokenActivitySummary.CombineDailyUsage(_account, _local, Today);
        if (next is null ? _published is null :
            _published is { } previous && (next with { DailyUsage = previous.DailyUsage }) == previous &&
            next.DailyUsage.SequenceEqual(previous.DailyUsage))
        {
            return;
        }

        _published = next;
        Updated?.Invoke(next);
    }

    public async ValueTask DisposeAsync()
    {
        Task? run;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            run = _runTask;
        }

        try
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
            if (run is not null)
            {
                await run.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            _accountWake.Dispose();
            _localWake.Dispose();
            _lifetime.Dispose();
        }
    }
}
