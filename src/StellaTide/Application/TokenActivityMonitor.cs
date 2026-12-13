using StellaTide.Application.Plugins;
using StellaTide.Domain;

namespace StellaTide.Application;

internal sealed class TokenActivityMonitor : IDataSource<TokenActivitySummary?>
{
    private static readonly TimeSpan AccountRequestTimeout = TimeSpan.FromSeconds(8);

    private readonly Func<IAccountTokenSource> _createAccountSource;
    private readonly Func<DateOnly, DateOnly, CancellationToken, IReadOnlyList<DailyTokenUsage>> _readLocal;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _localRefreshInterval;
    private readonly object _stateLock = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _localWake = new(0, 1);
    private readonly SemaphoreSlim _accountWake = new(0, 1);
    private Task? _runTask;
    private DateOnly? _accountRequestedOn;
    private TokenActivitySummary? _account;
    private IReadOnlyList<DailyTokenUsage> _local = [];
    private TokenActivitySummary? _published;
    private Action<TokenActivitySummary?>? _publish;
    private Task? _shutdown;

    internal TokenActivityMonitor(
        Func<IAccountTokenSource> createAccountSource,
        Func<DateOnly, DateOnly, CancellationToken, IReadOnlyList<DailyTokenUsage>> readLocal,
        TimeProvider? clock = null,
        TimeSpan? localRefreshInterval = null)
    {
        _createAccountSource = createAccountSource;
        _readLocal = readLocal;
        _clock = clock ?? TimeProvider.System;
        _localRefreshInterval = localRefreshInterval ?? TimeSpan.FromSeconds(5);
    }

    public event EventHandler<string>? DiagnosticMessage;

    public void Start(Action<TokenActivitySummary?> publish)
    {
        ArgumentNullException.ThrowIfNull(publish);
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            if (_runTask is not null)
            {
                throw new InvalidOperationException("The token activity source is already running.");
            }

            _publish = publish;
            var stopping = _lifetime.Token;
            _runTask = Task.WhenAll(
                Task.Run(() => RunLocalAsync(stopping)),
                Task.Run(() => RunAccountAsync(stopping)));
        }
    }

    public void RequestRefresh()
    {
        lock (_stateLock)
        {
            if (_publish is null)
            {
                return;
            }

            Wake(_localWake);
            _accountRequestedOn = Today;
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
            // Use the existing local tick for startup and calendar changes, including wake from sleep.
            // Record the attempt even if the account is unavailable to avoid a retry loop.
            DateOnly today;
            lock (_stateLock)
            {
                today = Today;
                if (_accountRequestedOn != today)
                {
                    _accountRequestedOn = today;
                    Wake(_accountWake);
                }
            }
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
                await _localWake.WaitAsync(_localRefreshInterval, stopping).ConfigureAwait(false);
                continue;
            }

            localReadFailed = false;
            lock (_stateLock)
            {
                _local = local;
                Publish();
            }

            await _localWake.WaitAsync(_localRefreshInterval, stopping).ConfigureAwait(false);
        }
    }

    private async Task RunAccountAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            await _accountWake.WaitAsync(stopping).ConfigureAwait(false);
            TokenActivitySummary? account = null;
            try
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                request.CancelAfter(AccountRequestTimeout);
                var source = _createAccountSource();
                await using (source.ConfigureAwait(false))
                {
                    account = await source.ReadAsync(request.Token).ConfigureAwait(false);
                }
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
                lock (_stateLock)
                {
                    _account = account;
                    Publish();
                }
            }
        }
    }

    private DateOnly Today => DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);

    // Both workers enqueue notifications in the order that merged snapshots are produced.
    private void Publish()
    {
        if (_publish is null)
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
        _publish(next);
    }

    public ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            _publish = null;
            return new ValueTask(_shutdown ??= StopAsync());
        }
    }

    private async Task StopAsync()
    {
        try
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
            if (_runTask is not null)
            {
                await _runTask.ConfigureAwait(false);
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
