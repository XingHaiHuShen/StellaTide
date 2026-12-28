using StellaTide.Application.Plugins;
using StellaTide.Domain;

namespace StellaTide.Application;

internal delegate LocalTokenReading ReadLocalTokens(
    DateOnly firstDay, DateOnly lastDay, bool includeActivity, bool includeAnalysis, CancellationToken token);

internal sealed class TokenActivityMonitor : IDataSource<TokenReadings>
{
    private static readonly TimeSpan AccountRequestTimeout = TimeSpan.FromSeconds(8);

    private readonly Func<IAccountTokenSource>? _createAccountSource;
    private TokenModules _modules;
    private readonly TokenSourceProfile _profile;
    private CancellationTokenSource? _activeScan;
    private Task _cancellingScan = Task.CompletedTask;
    private readonly ReadLocalTokens _readLocal;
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
    private (string? Key, TokenActivitySummary? Summary) _account;
    private LocalTokenReading _local;
    private TokenReadings _published;
    private Action<TokenReadings>? _publish;
    private Task? _shutdown;

    internal TokenActivityMonitor(
        QuotaSource source,
        TokenModules modules,
        Func<IAccountTokenSource>? createAccountSource,
        ReadLocalTokens readLocal,
        TimeProvider? clock = null,
        TimeSpan? localRefreshInterval = null,
        UsageMonitor? usage = null)
    {
        if (modules == default) throw new ArgumentException("No token module is enabled.", nameof(modules));
        _modules = modules;
        _profile = TokenSourceProfile.For(source);
        _local = new(source, [], null);
        _published = new(null, null, source);
        var useAccount = modules.Activity && _profile.History == TokenHistoryMode.AccountWithLocalFallback;
        _createAccountSource = useAccount ? createAccountSource : null;
        _readLocal = readLocal;
        _clock = clock ?? TimeProvider.System;
        _localRefreshInterval = localRefreshInterval ?? TimeSpan.FromSeconds(5);
        _usage = useAccount ? usage : null;
    }

    public event EventHandler<string>? DiagnosticMessage;

    // Toggling the local breakdown cannot discard a verified account zero or
    // trigger another account read. Replace the delivery before waking the worker.
    internal static bool ChangeAnalysis(DataFeed<TokenReadings> feed, bool enabled) =>
        feed.TryReconfigure<TokenActivityMonitor>((monitor, publish) => monitor.SetAnalysis(enabled, publish));

    private TokenReadings SetAnalysis(bool enabled, Action<TokenReadings> publish)
    {
        lock (_stateLock)
        {
            _publish = publish;
            _modules = _modules with { Analysis = enabled };
            if (_activeScan is { IsCancellationRequested: false } scan)
                _cancellingScan = scan.CancelAsync();
            _local = _local with { Analysis = null };
            _published = _published with { Analysis = null };
            Wake(_localWake);
            return _published;
        }
    }

    public void Start(Action<TokenReadings> publish)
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
                _usage.SnapshotUpdated += OnQuotaUpdated;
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

            _accountGeneration++;
            _accountQueued = false;
            _account = default;
            Publish();
            // RequestAccount suppresses reads while sign-in is pending. A
            // successful replacement quota may not include an account ID.
            RequestAccount(Today);
        }
    }

    private void OnQuotaUpdated(UsageSnapshot snapshot)
    {
        // The first quota snapshot does not raise AccountChanged. History
        // may already have arrived on the independent startup connection.
        lock (_stateLock)
        {
            if (Conflicts(_account.Key, snapshot.RateLimits.AccountKey))
            {
                _account = default;
                Publish();
            }
        }
    }

    private static bool Conflicts(string? first, string? second) =>
        first is not null && second is not null && first != second;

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
            TokenModules modules;
            IReadOnlyList<DailyTokenUsage> priorDays;
            using var scan = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            lock (_stateLock)
            {
                modules = _modules;
                priorDays = _local.Daily;
                _activeScan = scan;
                today = Today;
                if (_accountRequestedOn != today)
                {
                    RequestAccount(today);
                }
            }
            LocalTokenReading? local = null;
            try
            {
                local = _readLocal(today.AddDays(1 - TokenActivitySummary.HistoryDays), today,
                    modules.Activity, modules.Analysis, scan.Token);
                localReadFailed = false;
            }
            catch (OperationCanceledException) when (scan.IsCancellationRequested)
            {
                // Scope changes wake the same worker with the new selection.
            }
            catch (Exception ex)
            {
                if (!localReadFailed)
                {
                    DiagnosticMessage?.Invoke(this, $"Local token statistics are temporarily unavailable ({ex.GetType().Name}).");
                }

                localReadFailed = true;
                var localOnly = _profile.History == TokenHistoryMode.LocalWindow;
                if (modules.Analysis || localOnly)
                {
                    local = new(_profile.Id, localOnly ? [] : priorDays, modules.Analysis
                        ? new(_profile.Id, UsageAnalysisScope.Local, today, [], IsPartial: true) : null);
                }
            }

            Task cancelled;
            lock (_stateLock)
            {
                _activeScan = null;
                cancelled = _cancellingScan;
                _cancellingScan = Task.CompletedTask;
                if (local != null && !scan.IsCancellationRequested)
                {
                    _local = local;
                    Publish();
                }
            }

            await cancelled.ConfigureAwait(false);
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
            string? key = null;
            var invalidated = false;
            try
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                request.CancelAfter(AccountRequestTimeout);
                var source = createSource();
                await using (source.ConfigureAwait(false))
                {
                    account = await source.ReadAsync(request.Token).ConfigureAwait(false);
                    key = source.AccountKey;
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (TokenAccountInvalidatedException)
            {
                invalidated = true;
                account = null;
            }
            catch (Exception ex)
            {
                DiagnosticMessage?.Invoke(this, $"Account token statistics request failed ({ex.GetType().Name}).");
                continue;
            }

            lock (_stateLock)
            {
                if (generation != _accountGeneration) continue;
                // Even without an identified quota, an empty history reply can
                // prove that the cached totals belong to a different account.
                if (invalidated || Conflicts(key, _usage?.AccountKey) ||
                    (account is null && Conflicts(key, _account.Key)))
                {
                    _account = default;
                }
                else if (account is not null)
                {
                    _account = (key, account);
                }
                else continue;
                Publish();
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

        var next = _profile.Project(_modules, _local, Today, _account.Summary);
        if (next.HasSameData(_published))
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
                _usage.SnapshotUpdated -= OnQuotaUpdated;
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
