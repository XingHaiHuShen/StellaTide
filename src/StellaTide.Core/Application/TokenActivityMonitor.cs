using StellaTide.Application.Plugins;
using StellaTide.Domain;

namespace StellaTide.Application;

internal sealed class TokenActivityMonitor : IDataSource<TokenActivitySummary?>
{
    private static readonly TimeSpan AccountRequestTimeout = TimeSpan.FromSeconds(8);

    private readonly Func<IAccountTokenSource>? _createAccountSource;
    private readonly Func<DateOnly, DateOnly, CancellationToken, IReadOnlyList<DailyTokenUsage>> _readLocal;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _localRefreshInterval;
    private readonly UsageMonitor? _usage;
    private readonly object _stateLock = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _localWake = new(0, 1);
    private readonly SemaphoreSlim _accountWake = new(0, 1);
    private Task? _runTask;
    private DateOnly? _accountRequestedOn;
    private int _accountGeneration;
    private bool _accountQueued;
    private TokenActivitySummary? _account;
    private IReadOnlyList<DailyTokenUsage> _local = [];
    private TokenActivitySummary? _published;
    private Action<TokenActivitySummary?>? _publish;
    private Task? _shutdown;

    internal TokenActivityMonitor(
        Func<IAccountTokenSource>? createAccountSource,
        Func<DateOnly, DateOnly, CancellationToken, IReadOnlyList<DailyTokenUsage>> readLocal,
        TimeProvider? clock = null,
        TimeSpan? localRefreshInterval = null,
        UsageMonitor? usage = null)
    {
        _createAccountSource = createAccountSource;
        _readLocal = readLocal;
        _clock = clock ?? TimeProvider.System;
        _localRefreshInterval = localRefreshInterval ?? TimeSpan.FromSeconds(5);
        _usage = usage;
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
            if (_usage is not null)
            {
                _usage.AccountChanged += OnAccountChanged;
            }
            var stopping = _lifetime.Token;
            var local = Task.Run(() => RunLocalAsync(stopping));
            _runTask = _createAccountSource is null ? local :
                Task.WhenAll(local, Task.Run(() => RunAccountAsync(_createAccountSource, stopping)));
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
            RequestAccount(Today);
        }
    }

    private void OnAccountChanged()
    {
        lock (_stateLock)
        {
            if (_publish is null)
            {
                return;
            }

            // Only count changes. The first quota snapshot can arrive during
            // the independent startup read without invalidating its result.
            _accountGeneration++;
            _accountQueued = false;
            _account = null;
            Publish();
            if (_usage?.AccountKey is not null)
            {
                RequestAccount(Today);
            }
        }
    }

    private void RequestAccount(DateOnly day)
    {
        _accountRequestedOn = day;
        if (_createAccountSource is not null && _usage?.IsAccountPending != true)
        {
            _accountQueued = true;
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
                    RequestAccount(today);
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

    private async Task RunAccountAsync(Func<IAccountTokenSource> createSource, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            await _accountWake.WaitAsync(stopping).ConfigureAwait(false);
            int generation;
            lock (_stateLock)
            {
                // A queued wake may have been invalidated or coalesced by a switch.
                if (!_accountQueued || _publish is null)
                {
                    continue;
                }
                _accountQueued = false;
                generation = _accountGeneration;
            }
            TokenActivitySummary? account;
            try
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                request.CancelAfter(AccountRequestTimeout);
                var source = createSource();
                await using (source.ConfigureAwait(false))
                {
                    account = await source.ReadAsync(request.Token).ConfigureAwait(false);
                }
                if (account is null) continue;
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (TokenAccountInvalidatedException)
            {
                // Keep the local days but drop both the account totals and its daily overrides.
                account = null;
            }
            catch (Exception ex)
            {
                DiagnosticMessage?.Invoke(this, $"Account token statistics request failed ({ex.GetType().Name}).");
                continue;
            }

            lock (_stateLock)
            {
                if (generation == _accountGeneration)
                {
                    _account = account;
                    Publish();
                }
            }
        }
    }

    private DateOnly Today => DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);

    // The workers and account changes enqueue snapshots in the same order under _stateLock.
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
            if (_usage is not null)
            {
                _usage.AccountChanged -= OnAccountChanged;
            }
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
