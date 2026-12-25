namespace StellaTide.Application;

public sealed record CodexSessionActivity(
    string SessionId, string TurnId, CodexTurnStatus Status, DateTimeOffset? ResultAt = null);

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
    private readonly Dictionary<string, Queue<string>> _recentEnds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _sessionEnds = new(StringComparer.Ordinal);
    private Task? _reconciliationTask;
    private Task? _localTask;
    private int _disposed;
    private bool _completionCheckFailed;
    private bool _readCheckFailed;
    private bool _remindersChanged;
    private DateTime _startedAt;
    private long _nextOrder;

    // A Stop hook also represents Interrupt. Keep the identity briefly for an exact
    // result lookup, without counting it as running or reporting success prematurely.
    private sealed record TrackedTurn(
        CodexActivitySignal Origin, long Order, CodexTurnStatus Status, bool Observed,
        bool FromHook, DateTimeOffset? Expires = null, bool Corroborated = false,
        int Misses = 0, DateTimeOffset? RetryAt = null, long ProgressTicks = 0, long? ApprovalTicks = null,
        long BatchCompletedTicks = 0, bool QuestionsPending = false, DateTimeOffset? ResultAt = null)
    {
        public bool Result => Status is CodexTurnStatus.Completed or CodexTurnStatus.Failed;
        public bool Pending => Expires is not null;
        public bool Active => !Result && !Pending && RetryAt is null;
        // A delayed Stop orders events within its turn, not the next turn's Start.
        public long TurnOrderTicks => (Pending || Result) && Origin.Kind == CodexActivitySignalKind.TurnStarted &&
            Origin.TimestampTicks > 0 ? Origin.TimestampTicks : ProgressTicks;
        public CodexSessionActivity? Display => Pending || RetryAt is not null || Result && !Observed
            ? null : new(Origin.SessionId, Origin.TurnId!, Status, ResultAt);
    }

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
                return IsActive && !Sessions.Any(t => t.Status is
                    CodexTurnStatus.Running or CodexTurnStatus.WaitingForApproval or CodexTurnStatus.WaitingForAnswer);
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
                    .OfType<CodexSessionActivity>().Concat(AdditionalWaits()).ToArray();
            }
        }
    }

    private IEnumerable<CodexSessionActivity> AdditionalWaits() =>
        _bridge.Interactions.Where(w => w.Wait.HasValue && !_turns.ContainsKey(w.SessionId) &&
            !Ended(w.SessionId, w.TurnId)).DistinctBy(w => w.SessionId)
            .Select(w => new CodexSessionActivity(w.SessionId, w.TurnId, w.Wait!.Value));

    private CodexTurnStatus? BridgeWait(CodexActivitySignal origin) =>
        _bridge.Interactions.FirstOrDefault(w => w.SessionId == origin.SessionId && w.TurnId == origin.TurnId)?.Wait;

    private CodexSessionActivity? DisplayWithBridge(TrackedTurn turn)
    {
        if (turn.Result || turn.Pending)
        {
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
        if (_reminderStore is not null && _readStateReader is not null)
        {
            // Recheck the saved results before exposing them. Codex can mark a
            // thread read while the widget is closed.
            lock (_transitionLock)
            {
                foreach (var reminder in _reminderStore.Load())
                {
                    var origin = new CodexActivitySignal(CodexActivitySignalKind.TurnStopped,
                        reminder.SessionId, reminder.TurnId, reminder.TimestampTicks, Recovered: true);
                    RememberEnd(reminder.SessionId, reminder.TurnId);
                    if (_bridge.WasRead(reminder.SessionId, reminder.TurnId, reminder.Status))
                    {
                        _remindersChanged = true;
                        continue;
                    }
                    _turns[reminder.SessionId] = new(origin, ++_nextOrder, reminder.Status,
                        Observed: false, FromHook: false, ProgressTicks: reminder.TimestampTicks,
                        ResultAt: new DateTimeOffset(reminder.TimestampTicks, TimeSpan.Zero));
                }
                if (_turns.Count > 0 || _remindersChanged)
                {
                    Wake();
                }
            }
        }
        lock (_transitionLock) { PublishChanges(); }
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
        lock (_transitionLock)
        {
            if (_disposed != 0 || ReferenceEquals(_bridge, snapshot))
            {
                return;
            }
            _bridge = snapshot;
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
                        w.SessionId == id && w.TurnId == turn.Origin.TurnId);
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

    // Retain a short history because the pipe and rollout can each deliver
    // an older result after a new one has already replaced it.
    private bool Ended(string id, string turnId) =>
        _recentEnds.TryGetValue(id, out var ended) && ended.Contains(turnId);

    private void RememberEnd(string id, string turnId)
    {
        if (!_recentEnds.TryGetValue(id, out var ended))
        {
            _recentEnds[id] = ended = new Queue<string>();
        }
        if (!ended.Contains(turnId))
        {
            ended.Enqueue(turnId);
            if (ended.Count > 8)
            {
                ended.Dequeue();
            }
        }
    }

    private void ApplySignal(CodexActivitySignal signal, bool fromHook)
    {
        lock (_transitionLock)
        {
            if (_disposed != 0)
            {
                return;
            }

            var id = signal.SessionId;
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
            if (signal.Kind == CodexActivitySignalKind.SessionEnded && current is null &&
                (!signal.Recovered || signal.TimestampTicks >= _startedAt.Ticks))
            {
                foreach (var wait in _bridge.Interactions.Where(w => w.SessionId == id && w.Wait.HasValue))
                {
                    RememberEnd(id, wait.TurnId);
                }
                PublishChanges();
                return;
            }
            if (signal.Kind == CodexActivitySignalKind.TurnStopped && signal.TurnId is not null &&
                (current is null || (current.Result || current.Pending) && signal.TimestampTicks > current.ProgressTicks))
            {
                if (Ended(id, signal.TurnId))
                {
                    return;
                }
                RememberEnd(id, signal.TurnId);
                // The bridge can replace a complete start/stop pair while the widget
                // is closed. Its newer end supersedes a saved reminder without
                // manufacturing a notification for work we did not observe.
                if (signal.Recovered && signal.TimestampTicks < _startedAt.Ticks &&
                    current is { Result: true, Origin: { Recovered: true, Kind: CodexActivitySignalKind.TurnStopped } })
                {
                    SetTurn(id, null);
                    Wake();
                    return;
                }
                if (_completionReader is null || signal.TimestampTicks < _startedAt.Ticks ||
                    signal.TimestampTicks <= _sessionEnds.GetValueOrDefault(id))
                {
                    PublishChanges();
                    return;
                }
                // A short turn may finish before the first log poll. Confirm this
                // live stop without ever publishing a running or historical dot.
                current = new(signal, ++_nextOrder, CodexTurnStatus.Unknown, true, fromHook,
                    ProgressTicks: signal.TimestampTicks);
            }
            if (signal.Kind is CodexActivitySignalKind.TurnStarted or CodexActivitySignalKind.PermissionRequested
                or CodexActivitySignalKind.ToolCompleted && signal.TurnId is not null)
            {
                if (Ended(id, signal.TurnId) ||
                    signal.TimestampTicks > 0 && signal.TimestampTicks <= _sessionEnds.GetValueOrDefault(id))
                {
                    return;
                }
                var live = !signal.Recovered || fromHook && signal.TimestampTicks >= _startedAt.Ticks;
                var requesting = signal.Kind == CodexActivitySignalKind.PermissionRequested;
                if (current?.Origin.TurnId == signal.TurnId)
                {
                    // Preserve the bridge's exact timestamp for compare-before-write recovery.
                    var useHook = fromHook && signal.Kind == CodexActivitySignalKind.TurnStarted && (!current.FromHook ||
                        current.Origin.Kind != CodexActivitySignalKind.TurnStarted ||
                        signal.TimestampTicks > current.Origin.TimestampTicks);
                    if (!current.Pending && !current.Result && (useHook || live || signal.QuestionsPending.HasValue))
                    {
                        // Permission hooks have no tool ID. A parallel tool's
                        // completion says nothing about a pending approval.
                        var approval = current.ApprovalTicks;
                        if (requesting && (signal.TimestampTicks > current.BatchCompletedTicks || signal.TimestampTicks == 0))
                        {
                            approval = Math.Max(approval ?? 0, signal.TimestampTicks);
                        }
                        SetTurn(id, current with
                        {
                            Origin = useHook ? signal : current.Origin,
                            FromHook = current.FromHook || useHook,
                            Status = approval is not null ? CodexTurnStatus.WaitingForApproval :
                                live ? CodexTurnStatus.Running : current.Status,
                            ApprovalTicks = approval,
                            QuestionsPending = signal.QuestionsPending ?? current.QuestionsPending,
                            Observed = current.Observed || live,
                            Corroborated = current.Corroborated || !fromHook,
                            ProgressTicks = Math.Max(signal.TimestampTicks, current.ProgressTicks),
                            Misses = 0,
                            RetryAt = null
                        });
                    }
                    return;
                }
                if (current is not null && signal.TimestampTicks > 0 && signal.TimestampTicks < current.TurnOrderTicks)
                {
                    return;
                }
                if (current?.Active == true)
                {
                    DiagnosticMessage?.Invoke(this, "Recovered stale Codex activity state for one session.");
                    RememberEnd(id, current.Origin.TurnId!);
                }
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
                RememberEnd(id, current.Origin.TurnId!);
                if (_completionReader is not null)
                {
                    SetTurn(id, current with
                    {
                        Status = CodexTurnStatus.Unknown,
                        Observed = current.Observed || !signal.Recovered || signal.TimestampTicks >= _startedAt.Ticks,
                        Expires = _clock.GetUtcNow() + StopConfirmationWindow,
                        ProgressTicks = Math.Max(current.ProgressTicks, signal.TimestampTicks),
                        ApprovalTicks = null,
                        QuestionsPending = false,
                        RetryAt = null
                    });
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

    // All state changes and event delivery are ordered by _transitionLock.
    private void SetTurn(string id, TrackedTurn? turn)
    {
        var previous = _turns.GetValueOrDefault(id);
        if (previous == turn)
        {
            return;
        }

        if (turn is null)
        {
            _turns.Remove(id);
        }
        else
        {
            _turns[id] = turn;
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
        PublishChanges();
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
        var next = _turns.Values.Min(t => t.Expires);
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
                lock (_transitionLock) { pending = _turns.Values.Any(t => t.Pending); }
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
            TrackedTurn[] turns;
            TrackedTurn[] resultsToCheck;
            lock (_transitionLock)
            {
                var now = _clock.GetUtcNow();
                turns = _turns.Values.Where(t => t.Pending || t.Active && (!urgentOnly || !t.Observed)
                    || t.RetryAt <= now).ToArray();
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
            SaveReminders();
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
                    SetTurn(id, null);
                }
                else if (!result.Observed)
                {
                    SetTurn(id, result with { Observed = true });
                }
            }
        }
    }

    // Writes are serialized by the reconciliation gate, never under the signal lock.
    private void SaveReminders()
    {
        ActivityReminder[] reminders;
        lock (_transitionLock)
        {
            if (!_remindersChanged || _reminderStore is null)
            {
                return;
            }
            _remindersChanged = false;
            reminders = _turns.Values.Where(t => t.Result).OrderBy(t => t.Order)
                .Select(t => new ActivityReminder(t.Origin.SessionId, t.Origin.TurnId!, t.Status,
                    t.ResultAt?.UtcTicks ?? t.ProgressTicks))
                .ToArray();
        }
        _reminderStore.Save(reminders);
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
            if (_disposed != 0 || !ReferenceEquals(_turns.GetValueOrDefault(start.SessionId), turn))
            {
                return null;
            }

            var status = observation.Status;
            // An approval pauses a live turn. A separate app-server can report
            // inProgress or notLoaded during the entire wait.
            if (turn.ApprovalTicks is not null && status is
                CodexTurnStatus.Running or CodexTurnStatus.Unknown or CodexTurnStatus.NotLoaded)
            {
                return failure;
            }
            if (status == CodexTurnStatus.NotLoaded)
            {
                // Ephemeral sessions can leave a lone start and no local history.
                // Back off instead of declaring completion. A fresh event revives it.
                if (!turn.Pending && !turn.Corroborated)
                {
                    var misses = turn.Misses + 1;
                    SetTurn(start.SessionId, turn with
                    {
                        Status = CodexTurnStatus.Unknown,
                        Misses = misses,
                        RetryAt = !turn.Observed || misses >= 3 ? _clock.GetUtcNow().AddMinutes(1) : null
                    });
                }
                return null;
            }

            // Replayed hooks can also carry live events. Only retire an unobserved start,
            // rechecking Bridge here because a wait can change without replacing the turn.
            var superseded = observation.Superseded && turn.FromHook && !turn.Observed && !turn.Pending &&
                start is { Recovered: true, Kind: CodexActivitySignalKind.TurnStarted } &&
                !turn.QuestionsPending && BridgeWait(start) is null;
            if (status == CodexTurnStatus.Running || status == CodexTurnStatus.Unknown && !superseded)
            {
                // Missing history is inconclusive. A positive live result repairs an
                // uncertain start, but cannot undo a later explicit Stop.
                if (!turn.Pending && (status == CodexTurnStatus.Running || failure is not null || turn.Misses > 0))
                {
                    SetTurn(start.SessionId, turn with
                    {
                        Status = status,
                        Observed = turn.Observed || status == CodexTurnStatus.Running,
                        Corroborated = turn.Corroborated || status == CodexTurnStatus.Running,
                        Misses = 0,
                        RetryAt = null
                    });
                }
                return failure;
            }

            RememberEnd(start.SessionId, start.TurnId!);
            var show = turn.Observed && turn.RetryAt is null &&
                status is CodexTurnStatus.Completed or CodexTurnStatus.Failed &&
                !_bridge.WasRead(start.SessionId, start.TurnId!, status);
            // Codex reports whole seconds. Keep the finer Stop timestamp only for
            // that same second. Without Stop, progress may be the start of a long turn.
            var resultAt = observation.CompletedAt;
            if (turn.Pending && resultAt is { } end &&
                turn.ProgressTicks - end.UtcTicks is >= 0 and < TimeSpan.TicksPerSecond)
            {
                resultAt = new DateTimeOffset(turn.ProgressTicks, TimeSpan.Zero);
            }
            SetTurn(start.SessionId, show ? turn with
            {
                Status = status,
                ResultAt = resultAt,
                Expires = null,
                ApprovalTicks = null,
                QuestionsPending = false,
                ProgressTicks = turn.ProgressTicks > 0 ? turn.ProgressTicks : _clock.GetUtcNow().UtcTicks
            } : null);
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
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_reconciliationTask ?? Task.CompletedTask, _localTask ?? Task.CompletedTask,
                _bridgeTask ?? Task.CompletedTask)
            .ConfigureAwait(false);
        await _expiry.DisposeAsync().ConfigureAwait(false);
        await _reconciliationGate.WaitAsync().ConfigureAwait(false);
        SaveReminders();
        _reconciliationGate.Release();
        await _source.DisposeAsync().ConfigureAwait(false);
        _lifetime.Dispose();
        if (_completionReader is IAsyncDisposable disposableReader)
        {
            await disposableReader.DisposeAsync().ConfigureAwait(false);
        }
        _reconciliationGate.Dispose();
        _wake.Dispose();
    }
}
