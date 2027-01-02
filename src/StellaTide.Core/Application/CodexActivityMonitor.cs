namespace StellaTide.Application;

public sealed record CodexSessionActivity(
    string SessionId, string TurnId, CodexTurnStatus Status, DateTimeOffset? ResultAt = null, bool SideChat = false)
{
    // A generic request shares the question indicator but keeps its own label.
    internal CodexTurnStatus DotStatus => Status == CodexTurnStatus.WaitingForAction
        ? CodexTurnStatus.WaitingForAnswer : Status;
}

public sealed class CodexActivityMonitor : IAsyncDisposable
{
    private static readonly TimeSpan StopRetryInterval = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan StopConfirmationWindow = TimeSpan.FromSeconds(8);

    private readonly object _transitionLock = new();
    private readonly ICodexActivitySignalSource _source;
    private readonly ICodexTurnCompletionReader? _completionReader;
    private readonly ICodexReadStateReader? _readStateReader;
    private readonly IActivityReminderStore? _reminderStore;
    private readonly Func<ActivityBridgeSnapshot>? _readBridge;
    private ActivityBridgeSnapshot _bridge = ActivityBridgeSnapshot.Empty;
    private Task? _bridgeTask;
    private IReadOnlyList<CodexSessionActivity> _published = [];
    private readonly Func<DateTime, CancellationToken, Task<IReadOnlyList<CodexActivitySignal>>>? _readLocalEvents;
    private readonly TimeSpan _reconciliationInterval;
    private readonly TimeSpan _requestTimeout;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _reconciliationGate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly TimeProvider _clock;
    private readonly ITimer _expiry;
    private readonly Dictionary<string, TrackedTurn> _turns = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Session, string Turn), BridgeSideChat> _sideChats = [];
    private readonly ActivityStopHistory _stops = new();
    private readonly Dictionary<string, long> _sessionEnds = new(StringComparer.Ordinal);
    private Task? _reconciliationTask;
    private Task? _localTask;
    private int _disposed;
    private bool _completionCheckFailed;
    private bool _readCheckFailed;
    private bool _remindersChanged;
    private bool _retryReminderSave;
    private Dictionary<string, RestoreActivity>? _restoreStops;
    private DateTime _startedAt;
    private long _nextOrder;

    public CodexActivityMonitor(
        ICodexActivitySignalSource source,
        ICodexTurnCompletionReader? completionReader = null,
        TimeSpan? reconciliationInterval = null,
        TimeSpan? requestTimeout = null,
        Func<DateTime, CancellationToken, Task<IReadOnlyList<CodexActivitySignal>>>? readLocalEvents = null,
        TimeProvider? clock = null,
        ICodexReadStateReader? readStateReader = null,
        IActivityReminderStore? reminderStore = null,
        Func<ActivityBridgeSnapshot>? readBridge = null)
    {
        _source = source;
        _completionReader = completionReader;
        _readStateReader = readStateReader;
        _reminderStore = reminderStore;
        _readBridge = readBridge;
        _readLocalEvents = readLocalEvents;
        _reconciliationInterval = reconciliationInterval ?? TimeSpan.FromSeconds(3);
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(5);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_reconciliationInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_requestTimeout, TimeSpan.Zero);
        _clock = clock ?? TimeProvider.System;
        _expiry = _clock.CreateTimer(_ => Expire(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public event Action<bool>? ActivityChanged;
    public event Action<IReadOnlyList<CodexSessionActivity>>? SessionsChanged;
    public event EventHandler<string>? DiagnosticMessage;

    public bool IsActive
    {
        get { lock (_transitionLock) { return HasActivity(Sessions); } }
    }

    private static bool HasActivity(IReadOnlyList<CodexSessionActivity> sessions) =>
        sessions.Any(t => t.Status is not (CodexTurnStatus.Completed or CodexTurnStatus.Failed));

    public bool IsUncertain
    {
        get
        {
            lock (_transitionLock)
            {
                var sessions = Sessions;
                return HasActivity(sessions) && !sessions.Any(t => t.Status is CodexTurnStatus.Running or
                    CodexTurnStatus.WaitingForApproval or CodexTurnStatus.WaitingForAnswer or CodexTurnStatus.WaitingForAction);
            }
        }
    }

    public IReadOnlyList<CodexSessionActivity> Sessions
    {
        get
        {
            lock (_transitionLock)
            {
                return _turns.Values.OrderBy(t => t.Order).Select(DisplayWithBridge)
                    .OfType<CodexSessionActivity>().Concat(AdditionalBridgeSessions()).ToArray();
            }
        }
    }

    private IEnumerable<CodexSessionActivity> AdditionalBridgeSessions() =>
        _bridge.Interactions.Where(w => !_turns.ContainsKey(w.SessionId)).Select(BridgeDisplay)
            .OfType<CodexSessionActivity>().DistinctBy(s => s.SessionId);

    private CodexSessionActivity? BridgeDisplay(BridgeInteraction item)
    {
        if (item.SideChat)
            return _sideChats.GetValueOrDefault((item.SessionId, item.TurnId))?.Display(item);
        return item.Wait is { } wait && !_stops.Ended(item.SessionId, item.TurnId)
            ? new(item.SessionId, item.TurnId, wait) : null;
    }

    private CodexTurnStatus? BridgeWait(CodexActivitySignal origin) =>
        _bridge.Interactions.FirstOrDefault(w => !w.SideChat && w.SessionId == origin.SessionId && w.TurnId == origin.TurnId)?.Wait;

    private CodexSessionActivity? DisplayWithBridge(TrackedTurn turn)
    {
        if (turn.Result || turn.Pending)
        {
            // Another turn may have reached a prompt before its Start arrived.
            // A transient wait can take priority without clearing a saved outcome.
            foreach (var item in _bridge.Interactions)
            {
                if (item.SessionId == turn.Origin.SessionId && item.TurnId != turn.Origin.TurnId &&
                    BridgeDisplay(item) is { } other) return other;
            }
            return turn.Display;
        }
        var wait = BridgeWait(turn.Origin);
        if (turn.QuestionsPending && wait is null)
        {
            wait = CodexTurnStatus.WaitingForAnswer;
        }
        return wait is null || turn.Status == CodexTurnStatus.WaitingForApproval
            ? turn.Display : new(turn.Origin.SessionId, turn.Origin.TurnId!, wait.Value);
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (_startedAt != default)
        {
            return;
        }

        _startedAt = _clock.GetUtcNow().UtcDateTime;
        if (_readBridge is not null)
        {
            _bridge = await Task.Run(_readBridge, cancellationToken).ConfigureAwait(false);
        }
        if (_reminderStore is not null)
        {
            RestoreReminders();
            lock (_transitionLock)
            {
                if (_turns.Count > 0 || _remindersChanged)
                {
                    Wake();
                }
            }
        }
        lock (_transitionLock)
        {
            UpdateSideChats(_bridge);
            PublishChanges();
        }
        _source.SignalReceived += SourceOnSignalReceived;
        await _source.StartAsync(cancellationToken).ConfigureAwait(false);
        if (_completionReader is not null)
        {
            _reconciliationTask = Task.Run(() => RunReconciliationAsync(_lifetime.Token), CancellationToken.None);
        }
        if (_readLocalEvents is not null)
        {
            _localTask = Task.Run(() => ReadLocalEventsAsync(_lifetime.Token), CancellationToken.None);
        }
        if (_readBridge is not null)
        {
            _bridgeTask = Task.Run(() => FollowBridgeAsync(_lifetime.Token), CancellationToken.None);
        }
    }

    private async Task FollowBridgeAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                RefreshBridge();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    internal void RefreshBridge()
    {
        var snapshot = _readBridge!();
        List<CodexActivitySignal>? retired;
        lock (_transitionLock)
        {
            if (_disposed != 0 || ReferenceEquals(_bridge, snapshot))
            {
                return;
            }
            _bridge = snapshot;
            retired = UpdateSideChats(snapshot);
            foreach (var (id, turn) in _turns.ToArray())
            {
                if (turn.Result && snapshot.WasRead(id, turn.Origin.TurnId!, turn.Status))
                {
                    _turns.Remove(id);
                    _remindersChanged = true;
                    Wake();
                }
                else if (turn.ApprovalTicks.HasValue)
                {
                    var interaction = snapshot.Interactions.FirstOrDefault(w =>
                        !w.SideChat && w.SessionId == id && w.TurnId == turn.Origin.TurnId);
                    if (interaction is { Approval: false } && interaction.ApprovalSettledTicks > turn.ApprovalTicks)
                    {
                        _turns[id] = turn with
                        {
                            Status = CodexTurnStatus.Running,
                            ApprovalTicks = null,
                            BatchCompletedTicks = Math.Max(turn.BatchCompletedTicks, interaction.ApprovalSettledTicks)
                        };
                    }
                }
            }
            PublishChanges();
        }
        // The source checks the exact saved timestamp under its own mutex.
        // Keep that I/O outside the transition lock. This is not a read receipt.
        if (retired is not null)
            foreach (var start in retired) _source.AcknowledgeCompletion(start);
    }

    private List<CodexActivitySignal>? UpdateSideChats(ActivityBridgeSnapshot snapshot)
    {
        List<CodexActivitySignal>? retired = null;
        if (_sideChats.Count > 0)
        {
            var live = snapshot.Interactions.Where(i => i.SideChat).Select(i => (i.SessionId, i.TurnId)).ToHashSet();
            foreach (var (key, prior) in _sideChats)
            {
                if (live.Contains(key)) continue;
                _sideChats.Remove(key);
                _stops.Remember(key.Session, key.Turn);
                if (prior.SavedStart is { } start) (retired ??= []).Add(start);
            }
        }
        foreach (var item in snapshot.Interactions)
        {
            if (!item.SideChat) continue;
            var id = item.SessionId;
            var key = (id, item.TurnId);
            if (_sideChats.TryGetValue(key, out var side))
            {
                side.Update(item);
                continue;
            }
            if (_stops.Ended(id, item.TurnId, confirmedOnly: true)) continue;
            _turns.TryGetValue(id, out var current);
            side = new(item.SampleTicks);
            if (current?.Origin.TurnId != item.TurnId)
            {
                // As with a newer Start, retire an older hook-only replay.
                // Leave saved results and independently confirmed turns alone.
                if (current is { FromHook: true, Corroborated: false, Result: false, Pending: false } &&
                    side.PredatesFirstSample(current.ProgressTicks) && BridgeWait(current.Origin) is null)
                {
                    _stops.Remember(id, current.Origin.TurnId!);
                    UpdateTurn(id, null);
                }
                current = null;
            }
            if (current is { Result: true } or { Corroborated: true }) continue;
            if (_restoreStops?.GetValueOrDefault(id) is { Stop: { } stop } prior && stop.TurnId == item.TurnId)
                _restoreStops[id] = prior with { Stop = null };
            var checking = _stops.CancelCheck(id, item.TurnId, out var permission);
            if (checking) ScheduleExpiry();
            if (current is not null) UpdateTurn(id, null);
            _sideChats.Add(key, side);
            side.Update(item, current, checking || current?.Pending == true ? permission : null);
        }
        return retired;
    }

    private async Task ReadLocalEventsAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var unavailable = false;
        try
        {
            do
            {
                try
                {
                    var events = await _readLocalEvents!(_startedAt, cancellationToken).ConfigureAwait(false);
                    foreach (var signal in events)
                    {
                        ApplySignal(signal, fromHook: false);
                    }
                    unavailable = false;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    if (!unavailable)
                    {
                        DiagnosticMessage?.Invoke(this, $"Local activity check unavailable ({ex.GetType().Name}).");
                    }
                    unavailable = true;
                }
            } while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void SourceOnSignalReceived(CodexActivitySignal signal) => ApplySignal(signal, fromHook: true);

    private void ApplySignal(CodexActivitySignal signal, bool fromHook)
    {
        lock (_transitionLock)
        {
            if (_disposed != 0)
            {
                return;
            }

            var id = signal.SessionId;
            var live = signal.IsLive(fromHook, _startedAt);
            if (signal.TurnId is { } turnId && _sideChats.TryGetValue((id, turnId), out var side))
            {
                if (fromHook)
                {
                    side.ObserveHook(signal);
                    if (signal.Kind == CodexActivitySignalKind.PermissionRequested) PublishChanges();
                }
                return;
            }
            _turns.TryGetValue(id, out var current);
            if (signal.Kind == CodexActivitySignalKind.ToolBatchCompleted)
            {
                // A batch boundary alone can neither start a turn nor revive one.
                if (current is { Active: true } && signal.TurnId == current.Origin.TurnId &&
                    signal.TimestampTicks > current.BatchCompletedTicks)
                {
                    var resolved = current.ApprovalTicks < signal.TimestampTicks;
                    SetTurn(id, current with
                    {
                        BatchCompletedTicks = signal.TimestampTicks,
                        ApprovalTicks = resolved ? null : current.ApprovalTicks,
                        Status = resolved ? CodexTurnStatus.Running : current.Status
                    });
                }
                return;
            }
            // The bridge and the log tail arrive independently. Remember an end even
            // when the corresponding start has not arrived from the other source yet.
            if (signal.Kind == CodexActivitySignalKind.SessionEnded && signal.TimestampTicks > 0)
            {
                _sessionEnds[id] = Math.Max(_sessionEnds.GetValueOrDefault(id), signal.TimestampTicks);
            }
            if (signal.Kind == CodexActivitySignalKind.SessionEnded && live &&
                (current is null || current.Result || current.Pending))
            {
                foreach (var wait in _bridge.Interactions.Where(w => w.SessionId == id && w.Wait.HasValue))
                {
                    _stops.Remember(id, wait.TurnId);
                }
                PublishChanges();
                return;
            }
            if (signal.Kind == CodexActivitySignalKind.TurnStopped && signal.TurnId is not null &&
                (current is null || current.Result || current.Pending || live && current.Origin.TurnId != signal.TurnId))
            {
                if (_stops.Ended(id, signal.TurnId)) return;
                _stops.Remember(id, signal.TurnId);
                if (!live) RememberStopForRestore(signal);
                // A live stop may be a short turn between polls. Only a saved
                // result can be retired by work that predates monitoring.
                if (live || current is { Result: true, Origin.Recovered: true })
                {
                    ScheduleUnmatchedStop(signal, live);
                }
                // A historical Stop can immediately hide a Bridge-only wait.
                // Saved results change only after the exact lookup succeeds.
                if (live || _bridge.Interactions.Count > 0) PublishChanges();
                return;
            }
            if (signal.Kind is CodexActivitySignalKind.TurnStarted or CodexActivitySignalKind.PermissionRequested
                or CodexActivitySignalKind.ToolCompleted && signal.TurnId is not null)
            {
                var requesting = signal.Kind == CodexActivitySignalKind.PermissionRequested;
                if (_stops.Ended(id, signal.TurnId))
                {
                    // Do not display, extend or invalidate a pending check.
                    // Only a fork identified during that check may use this.
                    if (requesting && fromHook && _readBridge is not null)
                        _stops.Remember(id, signal.TurnId, permission: signal.TimestampTicks);
                    return;
                }
                if (signal.TimestampTicks > 0 && signal.TimestampTicks <= _sessionEnds.GetValueOrDefault(id) ||
                    fromHook && _sideChats.Count != 0 && _sideChats.Any(pair =>
                        pair.Key.Session == id && pair.Value.PredatesFirstSample(signal.TimestampTicks)))
                {
                    return;
                }
                if (requesting && signal.TimestampTicks > 0 && _bridge.Interactions.Any(w =>
                    w.SessionId == id && w.TurnId == signal.TurnId && !w.Approval &&
                    w.ApprovalSettledTicks > signal.TimestampTicks))
                {
                    return;
                }
                if (current?.Origin.TurnId == signal.TurnId)
                {
                    SetTurn(id, current.AfterProgress(signal, fromHook, live));
                    return;
                }
                if (current is not null && signal.TimestampTicks > 0 && signal.TimestampTicks < current.TurnOrderTicks)
                {
                    return;
                }
                if (current?.Active == true)
                {
                    DiagnosticMessage?.Invoke(this, "Recovered stale Codex activity state for one session.");
                    _stops.Remember(id, current.Origin.TurnId!);
                }
                _stops.ObserveStart(id, signal.TimestampTicks);
                SetTurn(id, new(signal, ++_nextOrder,
                    requesting ? CodexTurnStatus.WaitingForApproval :
                        live ? CodexTurnStatus.Running : CodexTurnStatus.Unknown, live, fromHook,
                    Corroborated: !fromHook, ProgressTicks: signal.TimestampTicks,
                    ApprovalTicks: requesting ? signal.TimestampTicks : null,
                    QuestionsPending: signal.QuestionsPending == true));
                if (!live)
                {
                    Wake();
                }
            }
            else if (current is { Pending: false, Result: false } &&
                (signal.Kind == CodexActivitySignalKind.TurnStopped && signal.TurnId == current.Origin.TurnId ||
                 signal.Kind == CodexActivitySignalKind.SessionEnded &&
                 (signal.TimestampTicks == 0 || signal.TimestampTicks >= current.ProgressTicks)))
            {
                _stops.Remember(id, current.Origin.TurnId!, permission: current.ApprovalTicks);
                if (_completionReader is not null)
                {
                    SetTurn(id, current.AwaitResult(signal, live, _clock.GetUtcNow() + StopConfirmationWindow));
                    Wake();
                }
                else
                {
                    SetTurn(id, null);
                }
            }
            else
            {
                return;
            }

            DiagnosticMessage?.Invoke(this,
                $"Activity event {signal.Kind}; hook={fromHook}; recovered={signal.Recovered}.");
        }
    }

    private void ScheduleUnmatchedStop(CodexActivitySignal signal, bool live)
    {
        var id = signal.SessionId;
        var previous = _turns.GetValueOrDefault(id);
        var priorTicks = previous?.StopCutoffTicks ?? 0;
        if (_completionReader is null || signal.TimestampTicks <= priorTicks ||
            signal.TimestampTicks <= _sessionEnds.GetValueOrDefault(id) ||
            live && signal.TimestampTicks < _startedAt.Ticks)
        {
            return;
        }
        var check = new TrackedTurn(signal, ++_nextOrder, CodexTurnStatus.Unknown, live, FromHook: false,
            Expires: _clock.GetUtcNow() + StopConfirmationWindow, ProgressTicks: signal.TimestampTicks);
        _stops.Track(check, priorTicks);
        ScheduleExpiry();
        Wake();
    }

    private bool ResolveUnmatchedStop(TrackedTurn check, CodexTurnObservation observation)
    {
        var id = check.Origin.SessionId;
        var now = _clock.GetUtcNow();
        if (_stops.ConfirmEnd(check, observation, _turns.GetValueOrDefault(id), now) is not { } end) return false;
        RememberConfirmedEnd(id, end);
        var show = check.Observed && !observation.Superseded &&
            end / TimeSpan.TicksPerSecond >= _startedAt.Ticks / TimeSpan.TicksPerSecond &&
            observation.Status is CodexTurnStatus.Completed or CodexTurnStatus.Failed &&
            !_bridge.WasRead(id, check.Origin.TurnId!, observation.Status);
        return UpdateTurn(id, show ? check.AsResult(observation, now) : null);
    }

    // All state changes and event delivery are ordered by _transitionLock.
    private void SetTurn(string id, TrackedTurn? turn)
    {
        if (!UpdateTurn(id, turn)) return;
        // The next poll may be past the deadline. Apply any verified replies
        // before publishing the end of the turn that was holding them back.
        if (_stops.HasPending && (turn is null || turn.Result || turn.Pending))
        {
            foreach (var (check, reply) in _stops.Deferred(id)) ResolveUnmatchedStop(check, reply);
        }
        PublishChanges();
    }

    // Return whether the visible list may have changed. A single receipt
    // response can update many turns before we need to rebuild that list.
    private bool UpdateTurn(string id, TrackedTurn? turn)
    {
        var previous = _turns.GetValueOrDefault(id);
        if (previous == turn)
        {
            return false;
        }

        // A live turn can finish and be read before the startup file unlocks.
        if (_restoreStops is not null && turn is { Observed: true, Origin.Kind: not CodexActivitySignalKind.TurnStopped })
            _restoreStops[id] = new(ObservedStart: true);

        if (turn is null)
        {
            _turns.Remove(id);
        }
        else
        {
            _turns[id] = turn;
        }

        // Progress can advance the timestamp or corroborate a turn without
        // changing a single dot. Keep the new identity for in-flight checks,
        // but avoid projecting every session again for each tool completion.
        if (previous is { Active: true } && turn is { Active: true } &&
            previous.Order == turn.Order && previous.Origin.TurnId == turn.Origin.TurnId &&
            previous.Status == turn.Status && previous.QuestionsPending == turn.QuestionsPending)
        {
            return false;
        }

        if (previous?.Expires != turn?.Expires)
        {
            ScheduleExpiry();
        }
        if ((previous?.Result == true || turn?.Result == true) && _reminderStore is not null)
        {
            _remindersChanged = true;
            if (previous?.Result == true && turn?.Active == true)
            {
                Wake();
            }
        }
        return true;
    }

    // The visible list can change independently of _turns, including when a
    // bridge-only wait ends. Compare with the snapshot actually sent to subscribers.
    private void PublishChanges()
    {
        var current = Sessions;
        if (_published.SequenceEqual(current))
        {
            return;
        }
        var wasActive = HasActivity(_published);
        _published = current;
        var active = HasActivity(current);
        if (wasActive != active)
        {
            ActivityChanged?.Invoke(active);
        }
        SessionsChanged?.Invoke(current);
    }

    private void ScheduleExpiry()
    {
        var next = _turns.Values.Select(t => t.Expires)
            .Concat(_stops.Pending.Select(s => s.Expires)).Min();
        var delay = next - _clock.GetUtcNow();
        _expiry.Change(delay.HasValue ? TimeSpan.FromTicks(Math.Max(0, delay.Value.Ticks)) : Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
    }

    private void Expire()
    {
        lock (_transitionLock)
        {
            if (_disposed != 0)
            {
                return;
            }
            var now = _clock.GetUtcNow();
            _stops.Expire(now);
            foreach (var pair in _turns.Where(p => p.Value.Expires <= now).ToArray())
            {
                SetTurn(pair.Key, null);
            }
            ScheduleExpiry();
        }
    }

    private void Wake()
    {
        if (_completionReader is not null && _wake.CurrentCount == 0)
        {
            _wake.Release();
        }
    }

    private async Task RunReconciliationAsync(CancellationToken cancellationToken)
    {
        var nextCheck = _clock.GetUtcNow() + _reconciliationInterval;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                bool pending;
                lock (_transitionLock) { pending = _stops.HasPending || _turns.Values.Any(t => t.Pending); }
                var delay = nextCheck - _clock.GetUtcNow();
                if (delay > TimeSpan.Zero)
                {
                    await _wake.WaitAsync(pending && StopRetryInterval < delay ? StopRetryInterval : delay,
                        cancellationToken).ConfigureAwait(false);
                }
                var urgentOnly = _clock.GetUtcNow() < nextCheck;
                await ReconcileAsync(urgentOnly, cancellationToken).ConfigureAwait(false);
                if (!urgentOnly)
                {
                    nextCheck = _clock.GetUtcNow() + _reconciliationInterval;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
        }
    }

    public Task ReconcileAsync(CancellationToken cancellationToken = default) =>
        ReconcileAsync(urgentOnly: false, cancellationToken);

    private async Task ReconcileAsync(bool urgentOnly, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (_completionReader is null)
        {
            return;
        }

        await _reconciliationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Use the normal poll for retries. Urgent stop checks can run every 400 ms.
            if (!urgentOnly && _restoreStops is not null) RestoreReminders();
            TrackedTurn[] turns;
            TrackedTurn[] resultsToCheck;
            lock (_transitionLock)
            {
                var now = _clock.GetUtcNow();
                turns = _turns.Values.Where(t => t.Pending || t.Active && (!urgentOnly || !t.Observed)
                    || t.RetryAt <= now).Concat(_stops.Unconfirmed).ToArray();
                resultsToCheck = _readStateReader is null ? [] :
                    _turns.Values.Where(t => t.Result && (!urgentOnly || !t.Observed)).ToArray();
            }
            var checks = Task.WhenAll(turns.Select(turn => CheckTurnAsync(turn, cancellationToken)));
            if (resultsToCheck.Length > 0)
            {
                await Task.WhenAll(checks, CheckReadStatesAsync(resultsToCheck, cancellationToken))
                    .ConfigureAwait(false);
            }
            var results = await checks.ConfigureAwait(false);
            var failure = Array.Find(results, error => error is not null);
            if (failure is not null && !_completionCheckFailed)
            {
                DiagnosticMessage?.Invoke(this, $"Activity completion check failed ({failure}).");
            }
            _completionCheckFailed = failure is not null;
        }
        finally
        {
            SaveReminders(urgentOnly);
            _reconciliationGate.Release();
        }
    }

    private async Task CheckReadStatesAsync(TrackedTurn[] results, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, CodexReadState>? states = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            timeout.CancelAfter(_requestTimeout);
            states = await _readStateReader!.ReadAsync(
                results.Select(t => t.Origin.SessionId).ToArray(), timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            _readCheckFailed = false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _lifetime.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            states = null;
            if (!_readCheckFailed)
            {
                DiagnosticMessage?.Invoke(this, $"Activity read state unavailable ({ex.GetType().Name}).");
            }
            _readCheckFailed = true;
        }

        lock (_transitionLock)
        {
            var changed = false;
            foreach (var result in results)
            {
                var id = result.Origin.SessionId;
                if (_disposed != 0 || !ReferenceEquals(_turns.GetValueOrDefault(id), result))
                {
                    continue;
                }
                // Missing receipts and transport failures are inconclusive.
                if (states?.GetValueOrDefault(id) == CodexReadState.Read)
                {
                    changed |= UpdateTurn(id, null);
                }
                else if (!result.Observed)
                {
                    changed |= UpdateTurn(id, result with { Observed = true });
                }
            }
            if (changed) PublishChanges();
        }
    }

    // Only needed while the startup file is inaccessible. A new live turn
    // supersedes an old result. A Stop alone needs evidence of a later end.
    private readonly record struct RestoreActivity(
        CodexActivitySignal? Stop = null, long ConfirmedEndTicks = 0, bool ObservedStart = false);

    private void RememberStopForRestore(CodexActivitySignal signal)
    {
        if (_restoreStops is null) return;
        var prior = _restoreStops.GetValueOrDefault(signal.SessionId);
        if (!prior.ObservedStart && (prior.Stop is null || signal.TimestampTicks > prior.Stop.TimestampTicks))
            _restoreStops[signal.SessionId] = prior with { Stop = signal };
    }

    private void RememberConfirmedEnd(string id, long confirmedTicks)
    {
        if (_restoreStops is null) return;
        var prior = _restoreStops.GetValueOrDefault(id);
        if (confirmedTicks > prior.ConfirmedEndTicks)
            _restoreStops[id] = prior with { ConfirmedEndTicks = confirmedTicks };
    }

    // A locked file can reverse startup order. Ignore the same historical
    // starts as a normal load, unless a live check or a wait corroborated one.
    private bool IsStaleReplay(TrackedTurn turn, ActivityReminder reminder) =>
        turn is { Observed: false, ApprovalTicks: null, QuestionsPending: false,
            Origin.Recovered: true, Origin.Kind: CodexActivitySignalKind.TurnStarted } &&
        (turn.Origin.TurnId == reminder.TurnId || turn.TurnOrderTicks > 0 && turn.TurnOrderTicks < reminder.TimestampTicks) &&
        BridgeWait(turn.Origin) is null;

    private void RestoreReminders()
    {
        var snapshot = _reminderStore!.ReadSnapshot();
        lock (_transitionLock)
        {
            if (snapshot.Status is ReminderReadStatus.Unavailable or ReminderReadStatus.Rejected)
            {
                _restoreStops ??= new(StringComparer.Ordinal);
                return;
            }

            var pending = _restoreStops;
            _restoreStops = null;
            foreach (var reminder in snapshot.Reminders)
            {
                var id = reminder.SessionId;
                var activity = pending?.GetValueOrDefault(id) ?? default;
                if (_turns.TryGetValue(id, out var replay) && IsStaleReplay(replay, reminder)) _turns.Remove(id);
                if (_turns.TryGetValue(id, out var current) || activity.ObservedStart ||
                    activity.ConfirmedEndTicks > reminder.TimestampTicks ||
                    _bridge.WasRead(id, reminder.TurnId, reminder.Status))
                {
                    if (current?.Origin.TurnId != reminder.TurnId) _stops.Remember(id, reminder.TurnId, confirmed: true);
                    _remindersChanged = true;
                    continue;
                }

                // Recheck read state before showing a restored result, even after
                // a delayed load. A replay of its own Stop is not a receipt.
                _stops.Remember(id, reminder.TurnId, confirmed: true);
                var origin = new CodexActivitySignal(CodexActivitySignalKind.TurnStopped,
                    id, reminder.TurnId, reminder.TimestampTicks, Recovered: true);
                _turns[id] = new(origin, ++_nextOrder, reminder.Status, Observed: false, FromHook: false,
                    ProgressTicks: reminder.TimestampTicks,
                    ResultAt: new DateTimeOffset(reminder.TimestampTicks, TimeSpan.Zero));
                if (_disposed == 0 && _completionReader is not null && activity.Stop is { } stop &&
                    stop.TurnId != reminder.TurnId && stop.TimestampTicks > reminder.TimestampTicks)
                {
                    ScheduleUnmatchedStop(stop, live: false);
                }
            }
            if (pending is not null && _disposed == 0) PublishChanges();
        }
    }

    // File access is serialized by the reconciliation gate, never under the signal lock.
    private void SaveReminders(bool urgentOnly = false)
    {
        if (_reminderStore is null || _restoreStops is not null || urgentOnly && _retryReminderSave) return;
        ActivityReminder[] reminders;
        lock (_transitionLock)
        {
            if (!_remindersChanged && !_retryReminderSave)
            {
                return;
            }
            _remindersChanged = false;
            reminders = _turns.Values.Where(t => t.Result).OrderBy(t => t.Order)
                .Select(t => new ActivityReminder(t.Origin.SessionId, t.Origin.TurnId!, t.Status,
                    t.ResultAt?.UtcTicks ?? t.ProgressTicks))
                .ToArray();
        }
        _retryReminderSave = !_reminderStore.TrySave(reminders);
    }

    private async Task<string?> CheckTurnAsync(TrackedTurn turn, CancellationToken cancellationToken)
    {
        var start = turn.Origin;
        CodexTurnObservation observation;
        string? failure = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _lifetime.Token);
            timeout.CancelAfter(_requestTimeout);
            observation = await _completionReader!.ReadStatusAsync(start.SessionId, start.TurnId!, timeout.Token)
                .ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested || _lifetime.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            observation = new(CodexTurnStatus.Unknown);
            failure = ex.GetType().Name;
        }

        lock (_transitionLock)
        {
            if (_disposed != 0) return null;
            if (start.Kind == CodexActivitySignalKind.TurnStopped)
            {
                if (ResolveUnmatchedStop(turn, observation)) PublishChanges();
                return failure;
            }
            if (!ReferenceEquals(_turns.GetValueOrDefault(start.SessionId), turn))
            {
                return null;
            }

            var now = _clock.GetUtcNow();
            if (turn.Expires <= now)
            {
                SetTurn(start.SessionId, null);
                return null;
            }
            var next = turn.AfterObservation(observation, now, failure is not null,
                BridgeWait(start) is not null);
            if (next is { Result: false })
            {
                SetTurn(start.SessionId, next);
                return failure;
            }

            _stops.Remember(start.SessionId, start.TurnId!, confirmed: true);
            if (observation.CompletedAt is { } end) _stops.AdvanceCutoff(start.SessionId, end.UtcTicks);
            SetTurn(start.SessionId, next is not null && !_bridge.WasRead(start.SessionId, start.TurnId!, next.Status)
                ? next : null);
        }

        if (turn.FromHook && start.Kind == CodexActivitySignalKind.TurnStarted)
        {
            _source.AcknowledgeCompletion(start);
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _source.SignalReceived -= SourceOnSignalReceived;
        using var lifetime = _lifetime;
        using var wake = _wake;
        using var gate = _reconciliationGate;
        try
        {
            await using var source = _source.ConfigureAwait(false);
            try
            {
                await Task.WhenAll(lifetime.CancelAsync(), _reconciliationTask ?? Task.CompletedTask,
                    _localTask ?? Task.CompletedTask, _bridgeTask ?? Task.CompletedTask).ConfigureAwait(false);
            }
            finally
            {
                // A file read can fail while cancellation is in flight. Finish
                // saving after all workers stop, even if one of them faulted.
                await _expiry.DisposeAsync().ConfigureAwait(false);
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_restoreStops is not null) RestoreReminders();
                    SaveReminders();
                }
                finally { gate.Release(); }
            }
        }
        finally
        {
            if (_completionReader is IAsyncDisposable reader)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
