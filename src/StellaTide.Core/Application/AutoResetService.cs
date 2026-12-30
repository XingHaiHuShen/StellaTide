using StellaTide.Domain;

namespace StellaTide.Application;

internal sealed record AutoResetState(
    bool CanEnable,
    bool Enabled,
    DateTimeOffset? NextAttemptAt,
    bool IsRunning,
    RateLimitResetUseStatus? LastResult)
{
    internal object? AccountGeneration { get; init; }
    internal bool PreferenceError { get; init; }
}

internal sealed class AutoResetService : IAsyncDisposable
{
    private static readonly TimeSpan LeadTime = ResetContext.LeadTime;
    private readonly Lock _gate = new();
    private readonly UsageMonitor _monitor;
    private readonly RateLimitResetUseCase _reset;
    private readonly IAutoResetPreferenceStore? _preferences;
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly Dictionary<Batch, Attempt> _attempts = [];
    // Interrupted probes have no request key and must not close overlapping
    // windows or consume a submission. Delay just this account and deadline.
    private readonly Dictionary<Batch, DateTimeOffset> _interrupted = [];
    private readonly Dictionary<(string Account, string? CreditId), ManualReset> _manual = [];
    // An active grant lives only in this process. Remove it from the next
    // startup's list before scheduling, so revocation never needs a disk write.
    private readonly HashSet<string> _activeOptIns = [];
    private readonly HashSet<string> _failedDisarms = [];
    private AutoResetState _current = new(false, false, null, false, null);
    private object? _accountGeneration;
    private UsageRateLimits? _limits;
    private bool _windowsRestored;
    private bool _enabled;
    private RateLimitResetUseStatus? _lastResult;
    private CancellationTokenSource? _active;
    private Task _worker = Task.CompletedTask;
    private Task? _disposeTask;

    internal AutoResetService(
        UsageMonitor monitor,
        RateLimitResetUseCase reset,
        IAutoResetPreferenceStore? preferences,
        TimeProvider? clock = null)
    {
        _monitor = monitor;
        _reset = reset;
        _preferences = preferences;
        _clock = clock ?? TimeProvider.System;
        RestoreWindows();
        _timer = _clock.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _monitor.AccountChanged += OnAccountChanged;
        _monitor.SnapshotUpdated += OnSnapshot;
        _reset.AvailabilityChanged += Recheck;
        _reset.CreditRedeemed += OnCreditRedeemed;
    }

    private void RestoreWindows()
    {
        if (_reset.RestoreWindows(_limits) is not { } windows) return;
        _windowsRestored = true;
        foreach (var window in windows)
        {
            if (window.Expiry is { } expiry)
            {
                _attempts[new Batch(window.Account, expiry)] = new Attempt(window.RetryCreditId, window.AutomaticAttempts,
                    window.RetryCreditId is null ? null : window.RetryAt ?? expiry - LeadTime);
            }
            if (window.ManualAt is { } at)
            {
                _manual[(window.Account, null)] = new ManualReset(at, window.Expiry);
            }
        }
    }

    internal event Action<AutoResetState>? Changed;

    internal AutoResetState Current
    {
        get { lock (_gate) { return _current; } }
    }

    internal bool TrySetEnabled(bool enabled, AutoResetState observed)
    {
        lock (_gate)
        {
            // Opting in needs an exact confirmation. Opting out must also work
            // if a preflight just started and the UI has not seen it yet.
            if (_disposeTask is not null || _limits?.AccountKey is not { } account || _monitor.AccountKey != account ||
                !ReferenceEquals(_accountGeneration, observed.AccountGeneration) ||
                (enabled && !ReferenceEquals(_current, observed)))
            {
                return false;
            }

            if (enabled)
            {
                _enabled = Activate(account);
            }
            else
            {
                _ = _active?.CancelAsync();
                _activeOptIns.Remove(account);
                _enabled = false;
                if (_failedDisarms.Contains(account))
                {
                    Disarm(account);
                }
            }
            _lastResult = null;
            Schedule();
            return _enabled == enabled && !_failedDisarms.Contains(account);
        }
    }

    private bool Activate(string account)
    {
        if (_activeOptIns.Contains(account)) return true;
        if (!Disarm(account))
        {
            return false;
        }
        _activeOptIns.Add(account);
        return true;
    }

    // The host may lose access to its pending-request journal after an
    // account switch. Revoke only the grant associated with that write.
    internal void Revoke(string account)
    {
        lock (_gate)
        {
            _activeOptIns.Remove(account);
            if (_disposeTask is not null || _limits?.AccountKey != account) return;
            _enabled = false;
            _ = _active?.CancelAsync();
            Schedule();
        }
    }

    private bool Disarm(string account)
    {
        if (_preferences?.TrySetEnabled(account, false) == false)
        {
            _failedDisarms.Add(account);
            return false;
        }
        _failedDisarms.Remove(account);
        return true;
    }

    private bool RestoreConsent(string account)
    {
        if (_activeOptIns.Contains(account)) return true;
        if (_preferences is null || _failedDisarms.Contains(account)) return false;
        var saved = _preferences.IsEnabled(account);
        if (saved.HasValue) return saved.Value && Activate(account);
        Disarm(account);
        return false;
    }

    private void OnAccountChanged()
    {
        if (!_monitor.IsAccountPending)
        {
            return;
        }
        lock (_gate)
        {
            if (_disposeTask is null)
            {
                _ = _active?.CancelAsync();
                _limits = null;
                _accountGeneration = new object();
                _enabled = false;
                _lastResult = null;
                Schedule();
            }
        }
    }

    private void OnSnapshot(UsageSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_disposeTask is not null)
            {
                return;
            }

            var account = snapshot.RateLimits.AccountKey;
            if (account is not null && _failedDisarms.Contains(account))
            {
                Disarm(account);
            }
            if (_limits?.AccountKey != account)
            {
                _ = _active?.CancelAsync();
                _accountGeneration = new object();
                _enabled = account is not null && RestoreConsent(account);
                _lastResult = null;
            }
            _limits = snapshot.ResetLimits;
            if (!_windowsRestored) RestoreWindows();
            RememberManualWindows();
            Schedule();
        }
    }

    internal void Recheck()
    {
        lock (_gate)
        {
            if (_disposeTask is null)
            {
                Schedule();
            }
        }
    }

    // A manual redemption closes the current round, even when it used a
    // different (or unnamed) card. Far in advance, suppress only the exact ID.
    private void OnCreditRedeemed(string? creditId, ResetContext context)
    {
        lock (_gate)
        {
            if (_disposeTask is not null || context.AccountKey is not { } account)
            {
                return;
            }
            if (context.AutomaticExpiry is { } deadline && creditId is not null)
            {
                // Even if cancellation interrupts the subsequent refresh, this
                // redemption is already confirmed and must not be retried.
                _attempts[new Batch(account, deadline)] = new Attempt(creditId, 0, null);
                return;
            }

            var now = _clock.GetUtcNow();
            if ((context.ManualWindowAt(now) ?? context.ManualWindowAt(context.ManualAt ?? now)) is { } closed)
            {
                _attempts[new Batch(account, closed)] = new Attempt(null, 0, null);
            }
            var expiry = _limits?.AccountKey == account
                ? _limits.ResetCredits?.Credits?.FirstOrDefault(credit => credit.Id == creditId)?.ExpiresAt
                : null;
            _manual[(account, creditId)] = new ManualReset(now, expiry);
            RememberManualWindows();
        }
    }

    private void RememberManualWindows()
    {
        if (_manual.Count == 0 || _limits?.AccountKey is not { } account ||
            _limits.ResetCredits?.Credits is not { } credits)
        {
            return;
        }

        // Count-only responses may reveal the expiring cards on a later read.
        // Keep the guard in memory even if the journal is temporarily locked.
        _reset.TrySaveResetGuards(account, credits);
        var now = _clock.GetUtcNow();
        foreach (var (key, reset) in _manual)
        {
            if (key.Account != account || now - reset.At >= LeadTime)
            {
                continue;
            }
            foreach (var credit in credits)
            {
                if (ResetContext.InWindow(credit, reset.At) && credit.ExpiresAt is { } expiry)
                {
                    _attempts[new Batch(account, expiry)] = new Attempt(credit.Id, 0, null);
                }
            }
        }
    }

    private void Schedule()
    {
        var now = _clock.GetUtcNow();
        // The original card can disappear before the last overlapping card expires.
        foreach (var batch in _attempts.Keys.Where(batch => now - batch.ExpiresAt >= LeadTime).ToArray())
        {
            _attempts.Remove(batch);
        }
        foreach (var batch in _interrupted.Keys.Where(batch => batch.ExpiresAt <= now).ToArray())
            _interrupted.Remove(batch);
        foreach (var pair in _manual.Where(pair => now - pair.Value.At >= LeadTime &&
            !(pair.Value.ExpiresAt > now)).ToArray())
        {
            _manual.Remove(pair.Key);
        }

        var next = _enabled && _active is null ? SelectTarget(now) : null;
        var delay = next is not null && !_reset.IsBusy
            ? TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling((next.Due - now).TotalMilliseconds), 1, uint.MaxValue - 1d))
            : Timeout.InfiniteTimeSpan;
        _timer.Change(delay, Timeout.InfiniteTimeSpan);
        var state = new AutoResetState(_limits?.AccountKey is not null, _enabled, next?.Due,
            _active is { IsCancellationRequested: false }, _lastResult)
        {
            AccountGeneration = _accountGeneration,
            PreferenceError = _limits?.AccountKey is { } account &&
                (_failedDisarms.Contains(account) || _enabled && !_windowsRestored)
        };
        if (_current != state)
        {
            _current = state;
            Changed?.Invoke(state);
        }
    }

    private Target? SelectTarget(DateTimeOffset now, string? requiredCredit = null)
    {
        if (!_windowsRestored || _limits?.AccountKey is not { } account ||
            _limits.ResetCredits is not { AvailableCount: > 0, Credits: { } credits })
        {
            return null;
        }

        Target? next = null;
        foreach (var credit in credits)
        {
            if ((requiredCredit is not null && credit.Id != requiredCredit) ||
                !credit.IsCodexRateLimitReset || credit.Status != "available" || string.IsNullOrWhiteSpace(credit.Id) ||
                credit.GrantedAt > now || credit.ExpiresAt is not { } expiry || expiry <= now)
            {
                continue;
            }
            var batch = new Batch(account, expiry);
            // [expiry - 60s, expiry) is half-open: exact neighboring minutes
            // are independent. A manual retry's guard can extend past the
            // selected credit's expiry. Only that same credit may retry.
            if (!_reset.CanSchedule(account, credit.Id, expiry) || _manual.ContainsKey((account, credit.Id)) ||
                _attempts.Any(other => other.Key.Account == account && other.Key.ExpiresAt != expiry &&
                    (other.Value.RetryAt is null || other.Value.CreditId != credit.Id) &&
                    ResetContext.Overlaps(other.Key.ExpiresAt, expiry, credit.GrantedAt)))
            {
                continue;
            }
            var due = expiry - LeadTime;
            if (_interrupted.TryGetValue(batch, out var resume) && resume > due)
            {
                if (resume >= expiry) continue;
                due = resume;
            }
            if (_attempts.TryGetValue(batch, out var attempt))
            {
                // Retries must pin the same card, even if the server reordered or capped the list.
                if (attempt.RetryAt is not { } retry || attempt.CreditId != credit.Id)
                {
                    continue;
                }
                // A wall-clock correction can move a retry outside the final minute.
                if (retry > due) due = retry;
            }
            if (next is null || due < next.Due ||
                (due == next.Due && string.CompareOrdinal(credit.Id, next.CreditId) < 0))
            {
                next = new Target(batch, credit.Id, due, credit.GrantedAt);
            }
        }
        return next;
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            if (_disposeTask is not null || !_enabled || _active is not null)
            {
                return;
            }
            var now = _clock.GetUtcNow();
            if (!_reset.IsBusy && SelectTarget(now) is { } target && target.Due <= now)
            {
                var source = new CancellationTokenSource(target.Batch.ExpiresAt - now);
                _active = source;
                var generation = _accountGeneration;
                // Never enter UsageMonitor while holding _gate. Snapshot events run under its own lock.
                _worker = Task.Run(() => RunAsync(target, source, generation));
            }
            Schedule();
        }
    }

    private async Task RunAsync(Target target, CancellationTokenSource source, object? generation)
    {
        RateLimitResetUseStatus? status = null;
        var submitted = false;
        UsageRateLimits? verified = null;

        bool Confirm(UsageSnapshot? fresh)
        {
            lock (_gate)
            {
                var now = _clock.GetUtcNow();
                if (source.IsCancellationRequested || !_enabled || now < target.Due)
                {
                    return false;
                }
                if (fresh is null)
                {
                    status = RateLimitResetUseStatus.Failed;
                    return false;
                }
                if (!ReferenceEquals(fresh.ResetLimits, _limits))
                {
                    // A newer read won the race. Reschedule from it without consuming this attempt.
                    return false;
                }
                if (SelectTarget(now, target.CreditId) != target)
                {
                    status = RateLimitResetUseStatus.NoCredit;
                    return false;
                }
                if (!ResetCreditSelection.HasGeneralWindow(fresh.ResetLimits, now, requireUsage: true))
                {
                    status = RateLimitResetUseStatus.NothingToReset;
                    return false;
                }
                verified = fresh.ResetLimits;
                submitted = true;
                return true;
            }
        }

        void CheckWrite()
        {
            // The clock may jump or a newer read can arrive while the key
            // is being saved. Check again inside the transport's write lock.
            lock (_gate)
            {
                var now = _clock.GetUtcNow();
                if (_disposeTask is not null || !_enabled || source.IsCancellationRequested ||
                    verified is null || !ReferenceEquals(verified, _limits) ||
                    !ReferenceEquals(verified, _monitor.CurrentResetLimits) || now < target.GrantedAt ||
                    now < target.Due || now >= target.Batch.ExpiresAt || target.Batch.ExpiresAt - now > LeadTime ||
                    !ResetCreditSelection.HasGeneralWindow(verified, now, requireUsage: true))
                    throw new OperationCanceledException(source.Token);
            }
        }

        try
        {
            var context = new ResetContext(target.Batch.Account, target.Batch.ExpiresAt)
                { GrantedAt = target.GrantedAt, BeforeSend = CheckWrite };
            var result = await _reset.TryUseAsync(target.CreditId, null, context, source.Token, Confirm).ConfigureAwait(false);
            status = result?.Status ?? status;
        }
        finally
        {
            lock (_gate)
            {
                _active = null;
                if (!source.IsCancellationRequested && status.HasValue)
                {
                    _lastResult = status;
                }
                // Once submitted, cancellation can leave the outcome unknown.
                // Preserve the original account's retry guard across sign-in changes.
                if ((!source.IsCancellationRequested || submitted) && status.HasValue)
                {
                    RecordAttempt(target, status.Value);
                }
                else if (!submitted && source.IsCancellationRequested && !ReferenceEquals(generation, _accountGeneration))
                {
                    // Older clients can announce a possible switch on every
                    // connection. Reuse the 5s/20s delays, capped by expiry.
                    var step = _interrupted.ContainsKey(target.Batch) ? 2 : 1;
                    _interrupted[target.Batch] = ResetContext.NextRetry(step, _clock.GetUtcNow(),
                        target.Batch.ExpiresAt) ?? target.Batch.ExpiresAt;
                }
                source.Dispose();
                if (_disposeTask is null)
                {
                    Schedule();
                }
            }
        }
    }

    private void RecordAttempt(Target target, RateLimitResetUseStatus status)
    {
        var prior = _attempts.GetValueOrDefault(target.Batch);
        if (prior is { RetryAt: null })
        {
            return;
        }
        var failures = 0;
        DateTimeOffset? retryAt = null;
        if (status is RateLimitResetUseStatus.Failed or RateLimitResetUseStatus.TimedOut)
        {
            failures = 1 + (prior?.Failures ?? 0);
            retryAt = ResetContext.NextRetry(failures, _clock.GetUtcNow(), target.Batch.ExpiresAt);
        }
        _attempts[target.Batch] = new Attempt(target.CreditId, failures, retryAt);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is null)
            {
                _monitor.AccountChanged -= OnAccountChanged;
                _monitor.SnapshotUpdated -= OnSnapshot;
                _reset.AvailabilityChanged -= Recheck;
                _reset.CreditRedeemed -= OnCreditRedeemed;
                _disposeTask = StopAsync();
            }
            return new ValueTask(_disposeTask);
        }
    }

    private async Task StopAsync()
    {
        await Task.WhenAll(_active?.CancelAsync() ?? Task.CompletedTask,
            _worker, _timer.DisposeAsync().AsTask()).ConfigureAwait(false);
        foreach (var account in _failedDisarms)
        {
            _preferences?.TrySetEnabled(account, false);
        }
    }

    internal bool SaveForCleanExit() => SaveAfterStop(restoreGrants: true);

    // The host clears saved grants separately, including accounts never seen here.
    internal bool SaveAfterSourceDisabled() => SaveAfterStop(restoreGrants: false);

    private bool SaveAfterStop(bool restoreGrants)
    {
        lock (_gate)
        {
            if (_disposeTask?.IsCompletedSuccessfully != true) return false;
            // Even a failed guard flush or a second shutdown must not rearm a disabled source.
            if (!restoreGrants) _activeOptIns.Clear();
            if (!_windowsRestored) RestoreWindows();
            if (!_windowsRestored) return false;
            // A manual receipt can matter after the next launch even when
            // automatic use was off. Flush all guards before restoring grants.
            var flushed = _reset.TrySaveResetGuards();
            var saved = flushed;
            foreach (var account in _activeOptIns)
            {
                // Do not rearm an account while the next process could miss a live guard.
                saved &= (flushed || _reset.TrySaveResetGuards(account)) &&
                    _preferences?.TrySetEnabled(account, true) != false;
            }
            return saved;
        }
    }

    private readonly record struct Batch(string Account, DateTimeOffset ExpiresAt);
    private sealed record Attempt(string? CreditId, int Failures, DateTimeOffset? RetryAt);
    private sealed record ManualReset(DateTimeOffset At, DateTimeOffset? ExpiresAt);
    private sealed record Target(Batch Batch, string CreditId, DateTimeOffset Due, DateTimeOffset GrantedAt);
}
