using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

public sealed class ActivityReconciliationTests : IDisposable
{
    private const string Session = "11111111-1111-4111-8111-111111111111";
    private static readonly DateTimeOffset Epoch = DateTimeOffset.FromUnixTimeSeconds(
        DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 120);
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("StellaTide.Tests.Activity.");
    private readonly ResetTestClock _clock = new(Epoch);
    private readonly Signals _signals = new();
    private readonly History _history = new();
    private ActivityReminderStore Store => new(Path.Combine(_home.FullName, "activity-reminders.json"));

    private static DateTimeOffset At(int seconds) => Epoch.AddSeconds(seconds);

    private CodexActivityMonitor CreateMonitor(
        Func<DateTime, CancellationToken, Task<IReadOnlyList<CodexActivitySignal>>>? read = null) =>
        new(_signals, new CodexTurnCompletionReader(_history), TimeSpan.FromHours(1),
            readLocalEvents: read, clock: _clock, readStateReader: new CodexReadStateReader(_history), reminderStore: Store);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LateRolloutCannotCancelANewerStopOrReviveItAfterAnotherStart(bool hookFirst, bool startsC)
    {
        var batch = new TaskCompletionSource<IReadOnlyList<CodexActivitySignal>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _history.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = false;
        await using var monitor = CreateMonitor((_, token) =>
        {
            if (delivered) return Task.FromResult<IReadOnlyList<CodexActivitySignal>>([]);
            delivered = true;
            return batch.Task.WaitAsync(token);
        });
        monitor.SessionsChanged += sessions =>
        {
            if (sessions.Any(s => s.SessionId == "marker")) applied.TrySetResult();
        };
        await monitor.StartAsync();
        _clock.Advance(21);
        if (hookFirst)
        {
            _signals.Stop("B", 16);
            await _history.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }

        // The marker proves the entire local batch was applied before the lookup returns.
        batch.SetResult([
            new(CodexActivitySignalKind.TurnStarted, Session, "A", At(10).UtcTicks),
            new(CodexActivitySignalKind.TurnStopped, Session, "A", At(12).UtcTicks),
            new(CodexActivitySignalKind.TurnStarted, Session, "B", At(13).UtcTicks),
            new(CodexActivitySignalKind.TurnStopped, Session, "B", At(16).UtcTicks),
            new(CodexActivitySignalKind.TurnStarted, "marker", "m", At(21).UtcTicks)
        ]);
        await applied.Task.WaitAsync(TimeSpan.FromSeconds(3));
        // The lookup may still see the snapshot from before C started.
        if (startsC) _signals.Start("C", 19);
        _history.Release.SetResult();
        await monitor.ReconcileAsync();
        if (startsC)
        {
            Assert.Equal(new CodexSessionActivity(Session, "C", CodexTurnStatus.Running),
                Assert.Single(monitor.Sessions, s => s.SessionId == Session));
            Assert.Empty(Store.Load());
            return;
        }

        Assert.Equal(new CodexSessionActivity(Session, "B", CodexTurnStatus.Completed, At(16)),
            Assert.Single(monitor.Sessions, s => s.SessionId == Session));
        Assert.Equal(new ActivityReminder(Session, "B", CodexTurnStatus.Completed, At(16).UtcTicks),
            Assert.Single(Store.Load()));
        _history.Read = true;
        await monitor.ReconcileAsync();
        _history.Read = false;
        _signals.Start("B", 13);
        _signals.Stop("B", 16);
        await monitor.ReconcileAsync();
        Assert.DoesNotContain(monitor.Sessions, s => s.SessionId == Session);
        Assert.Empty(Store.Load());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewerStopSurvivesAMissingStartEvenWhenThePreviousStopWasLost(bool stoppedA)
    {
        await using var monitor = CreateMonitor();
        await monitor.StartAsync();
        _clock.Advance(21);
        _signals.Start("A", 10);
        if (stoppedA) _signals.Stop("A", 12);
        _signals.Stop("B", 16);
        await monitor.ReconcileAsync();
        Assert.Equal("B", Assert.Single(monitor.Sessions).TurnId);
        Assert.Equal("B", Assert.Single(Store.Load()).TurnId);
    }

    [Theory]
    [InlineData("running")]
    [InlineData("approval")]
    [InlineData("question")]
    [InlineData("receipt")]
    [InlineData("same-second")]
    [InlineData("expired")]
    public async Task VerifiedStopWaitsForTheLiveTurnWithoutRepeatingItsLookup(string scenario)
    {
        var reader = new BlockedHistory { Previous = new(CodexTurnStatus.Running) };
        var bridge = scenario == "question"
            ? new ActivityBridgeSnapshot([new(Session, "A", false, true)], (_, _, _) => false)
            : ActivityBridgeSnapshot.Empty;
        await using var monitor = new CodexActivityMonitor(_signals, reader, TimeSpan.FromHours(1),
            clock: _clock, reminderStore: Store, readBridge: () => bridge);
        await monitor.StartAsync();
        _clock.Advance(17);
        _signals.Start("A", 10);
        if (scenario == "approval") _signals.Request("A", 11);
        _signals.Stop("B", 17);
        await monitor.ReconcileAsync();
        await monitor.ReconcileAsync();
        var expected = scenario switch
        {
            "approval" => CodexTurnStatus.WaitingForApproval,
            "question" => CodexTurnStatus.WaitingForAnswer,
            _ => CodexTurnStatus.Running
        };
        Assert.Equal(new CodexSessionActivity(Session, "A", expected), Assert.Single(monitor.Sessions));
        Assert.Empty(Store.Load());
        Assert.Equal(1, reader.BChecks);

        if (scenario == "expired") _clock.JumpWithoutFiring(9);
        if (scenario == "receipt")
        {
            bridge = new([], (id, turn, status) => id == Session && turn == "B" && status == CodexTurnStatus.Completed);
            monitor.RefreshBridge();
        }
        reader.Previous = new(CodexTurnStatus.Interrupted, At(scenario == "same-second" ? 16 : 12));
        await monitor.ReconcileAsync();
        Assert.Equal(1, reader.BChecks);
        if (scenario is "receipt" or "same-second" or "expired")
        {
            Assert.Empty(monitor.Sessions);
            Assert.Empty(Store.Load());
            return;
        }
        Assert.Equal(new CodexSessionActivity(Session, "B", CodexTurnStatus.Completed, At(16)),
            Assert.Single(monitor.Sessions));
        Assert.Equal("B", Assert.Single(Store.Load()).TurnId);
    }

    [Theory]
    [InlineData(false, "A", false)]
    [InlineData(true, "A", false)]
    [InlineData(false, "C", false)]
    [InlineData(true, "C", false)]
    [InlineData(false, "C", true)]
    [InlineData(true, "C", true)]
    public async Task StopWithoutStartOnlySupersedesAnEarlierResult(bool restarted, string stopped, bool laterStart)
    {
        // A failed at 12, B completed at 16. Both A's late Stop and C's fresh Stop arrive after 16.
        var saved = new ActivityReminder(Session, "B", CodexTurnStatus.Completed, At(16).UtcTicks);
        if (restarted)
        {
            Store.Save([saved]);
            _clock.Advance(30);
        }
        await using var monitor = CreateMonitor();
        await monitor.StartAsync();
        if (!restarted)
        {
            _clock.Advance(16);
            _signals.Start("B", 13);
            _signals.Stop("B", 16);
        }
        await monitor.ReconcileAsync();
        Assert.Equal(saved, Assert.Single(Store.Load()));

        if (!restarted) _clock.Advance(5);
        if (stopped == "C") _history.Turns = [Turn("C", "completed", 18, 19), .. _history.Turns];
        // The app-server can already know D before the listener sees its Start.
        // C still ended after B, but neither result should be announced for D.
        if (laterStart) _history.Turns = [Turn("D", "inProgress", 20, null), .. _history.Turns];
        _signals.Stop(stopped, stopped == "A" ? 17 : 19, restarted);
        await monitor.ReconcileAsync();
        if (stopped == "C" && (restarted || laterStart))
        {
            Assert.Empty(monitor.Sessions);
            Assert.Empty(Store.Load());
            return;
        }
        var expected = stopped == "A" ? saved : saved with { TurnId = "C", TimestampTicks = At(19).UtcTicks };
        Assert.Equal(expected, Assert.Single(Store.Load()));
        Assert.Equal(new CodexSessionActivity(Session, expected.TurnId, expected.Status,
            new DateTimeOffset(expected.TimestampTicks, TimeSpan.Zero)), Assert.Single(monitor.Sessions));
    }

    [Fact]
    public async Task DelayedStartSurvivesALateStopForAnUnobservedTurn()
    {
        _history.Turns = [Turn("B", "inProgress", 13, null), Turn("A", "failed", 10, 12)];
        await using var monitor = CreateMonitor();
        await monitor.StartAsync();
        _clock.Advance(14);
        _signals.Stop("A", 14);
        await monitor.ReconcileAsync();
        _signals.Start("B", 13);
        await monitor.ReconcileAsync();
        Assert.Equal(new CodexSessionActivity(Session, "B", CodexTurnStatus.Running), Assert.Single(monitor.Sessions));
        Assert.Empty(Store.Load());
    }

    [Fact]
    public async Task ALateStopForThePendingTurnDoesNotHideANewerShortTurn()
    {
        await using var monitor = CreateMonitor();
        await monitor.StartAsync();
        _clock.Advance(17);
        _signals.Start("A", 10);
        _signals.Stop("A", 17);
        _signals.Stop("B", 16);
        await monitor.ReconcileAsync();
        Assert.Equal("B", Assert.Single(monitor.Sessions).TurnId);
        Assert.Equal("B", Assert.Single(Store.Load()).TurnId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExpiredLookupCannotPublishEvenWhenTheTimerHasNotRun(bool sawStart)
    {
        var blocked = new BlockedHistory { BlockB = true };
        await using var monitor = new CodexActivityMonitor(_signals, blocked, TimeSpan.FromHours(1),
            clock: _clock, reminderStore: Store);
        await monitor.StartAsync();
        _clock.Advance(16);
        if (sawStart) _signals.Start("B", 13);
        _signals.Stop("B", 16);
        await blocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _clock.JumpWithoutFiring(9);
        blocked.Reply.SetResult(new(CodexTurnStatus.Completed, At(16)));
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        Assert.Empty(Store.Load());
    }

    [Theory]
    [InlineData("running")]
    [InlineData("approval")]
    [InlineData("question")]
    [InlineData("receipt")]
    [InlineData("timeout")]
    [InlineData("same-second")]
    [InlineData("missing-end")]
    public async Task OldResultStaysVisibleUntilAnotherStopIsProvenNewer(string change)
    {
        var blocked = new BlockedHistory();
        var bridge = ActivityBridgeSnapshot.Empty;
        await using var monitor = new CodexActivityMonitor(_signals, blocked, TimeSpan.FromHours(1),
            clock: _clock, reminderStore: Store, readBridge: () => bridge);
        await monitor.StartAsync();
        _clock.Advance(16);
        _signals.Start("B", 13);
        await monitor.ReconcileAsync();
        var saved = Assert.Single(Store.Load());
        _clock.Advance(3);
        _signals.Stop("C", 19);
        await blocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("B", Assert.Single(monitor.Sessions).TurnId);
        Assert.Equal(saved, Assert.Single(Store.Load()));

        if (change == "running") _signals.Start("D", 20);
        if (change == "approval") _signals.Request("D", 20);
        if (change == "question")
        {
            bridge = new([new(Session, "D", false, true)], (_, _, _) => false);
            monitor.RefreshBridge();
        }
        if (change == "receipt")
        {
            bridge = new([], (session, turn, status) =>
                session == Session && turn == "C" && status == CodexTurnStatus.Failed);
            monitor.RefreshBridge();
        }
        if (change == "timeout") _clock.Advance(9);
        CodexTurnStatus? newer = change switch
        {
            "running" => CodexTurnStatus.Running,
            "approval" => CodexTurnStatus.WaitingForApproval,
            "question" => CodexTurnStatus.WaitingForAnswer,
            _ => null
        };
        blocked.Reply.SetResult(new(CodexTurnStatus.Failed,
            change == "missing-end" ? null : At(change == "same-second" ? 16 : 19))
            { Superseded = newer.HasValue || change == "same-second" });
        await monitor.ReconcileAsync();
        if (newer is { } status)
            Assert.Equal(new CodexSessionActivity(Session, "D", status), Assert.Single(monitor.Sessions));
        else if (change == "receipt") Assert.Empty(monitor.Sessions);
        else Assert.Equal("B", Assert.Single(monitor.Sessions).TurnId);
        if (newer.HasValue || change == "receipt") Assert.Empty(Store.Load());
        else Assert.Equal(saved, Assert.Single(Store.Load()));
    }

    [Theory]
    [InlineData(CodexTurnStatus.Interrupted)]
    [InlineData(CodexTurnStatus.Completed)]
    public void AConfirmedEndBlocksSlowerRepliesEvenIfItLeavesNoVisibleResult(CodexTurnStatus status)
    {
        var stops = new ActivityStopHistory();
        var b = Check("B", 16);
        var c = Check("C", 19);
        var other = Check("X", 15, "other");
        foreach (var check in new[] { b, c, other }) stops.Track(check, 0);
        Assert.Equal(At(19).UtcTicks, stops.ConfirmEnd(c, new(status, At(19)), null, At(20)));
        Assert.Null(stops.ConfirmEnd(b, new(CodexTurnStatus.Failed, At(16)), null, At(20)));
        Assert.Equal(At(15).UtcTicks,
            stops.ConfirmEnd(other, new(CodexTurnStatus.Failed, At(15)), null, At(20)));
        Assert.False(stops.HasPending);
    }

    [Fact]
    public void ALongBurstBoundsUnmatchedLookupsAndIgnoresAnEvictedReply()
    {
        var stops = new ActivityStopHistory();
        var first = Check("first", 16);
        stops.Track(first, 0);
        for (var i = 0; i < 8; i++) stops.Track(Check($"turn{i}", 17), 0);
        Assert.Equal(8, stops.Pending.Count());
        Assert.Null(stops.ConfirmEnd(first, new(CodexTurnStatus.Failed, At(16)), null, At(18)));
        stops.Expire(At(25));
        Assert.Empty(stops.Pending);
    }

    private static TrackedTurn Check(string turn, int at, string session = Session) =>
        new(new(CodexActivitySignalKind.TurnStopped, session, turn, At(at).UtcTicks),
            at, CodexTurnStatus.Unknown, true, false, Expires: At(at + 8), ProgressTicks: At(at).UtcTicks);

    [Fact]
    public async Task AnEarlierPermissionCannotReopenAnApprovalSettledBeforeTheHookArrived()
    {
        var bridge = new ActivityBridgeSnapshot([new(Session, "B", false, true, At(14).UtcTicks)], (_, _, _) => false);
        await using var monitor = new CodexActivityMonitor(_signals, clock: _clock, readBridge: () => bridge);
        await monitor.StartAsync();
        _signals.Start("B", 10);
        _signals.Request("B", 13);
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Assert.Single(monitor.Sessions).Status);
        bridge = ActivityBridgeSnapshot.Empty;
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.Running, Assert.Single(monitor.Sessions).Status);
        _signals.Request("B", 15);
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
    }

    [Fact]
    public async Task VerifiedStopResolvesInTheSamePollAsThePreviousTurnsLateReply()
    {
        var reader = new BlockedHistory { Previous = new(CodexTurnStatus.Running) };
        await using var monitor = new CodexActivityMonitor(_signals, reader, TimeSpan.FromHours(1),
            clock: _clock, reminderStore: Store);
        await monitor.StartAsync();
        _clock.Advance(16);
        _signals.Start("A", 10);
        _signals.Stop("B", 16);
        await monitor.ReconcileAsync();
        Assert.Equal("A", Assert.Single(monitor.Sessions).TurnId);

        // The next retry would be too late. Both replies are already definitive.
        _clock.Advance(7);
        reader.Previous = null;
        var poll = monitor.ReconcileAsync();
        await reader.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        reader.Reply.SetResult(new(CodexTurnStatus.Interrupted, At(12)));
        await poll;
        _clock.Advance(1);
        Assert.Equal("B", Assert.Single(monitor.Sessions).TurnId);
        Assert.Equal("B", Assert.Single(Store.Load()).TurnId);
        Assert.Equal(1, reader.BChecks);
    }

    private sealed class BlockedHistory : ICodexTurnCompletionReader
    {
        public CodexTurnObservation? Previous { get; set; }
        public int BChecks { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<CodexTurnObservation> Reply { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<CodexTurnObservation> ReadStatusAsync(string sessionId, string turnId, CancellationToken token)
        {
            if (turnId == "A" && Previous is { } previous) return Task.FromResult(previous);
            if (turnId == "B" && !BlockB)
            {
                BChecks++;
                return Task.FromResult(new CodexTurnObservation(CodexTurnStatus.Completed, At(16)));
            }
            if (turnId == "D") return Task.FromResult(new CodexTurnObservation(CodexTurnStatus.Running));
            Entered.TrySetResult();
            return Reply.Task.WaitAsync(token);
        }
        public bool BlockB { get; init; }
    }

    [Theory]
    [InlineData("completed", CodexTurnStatus.Completed)]
    [InlineData("failed", CodexTurnStatus.Failed)]
    [InlineData("interrupted", CodexTurnStatus.Interrupted)]
    public async Task FirstDefinitiveReplyAfterBackoffResolvesAnObservedTurn(string status, CodexTurnStatus expected)
    {
        _history.NotLoaded = true;
        await using var monitor = CreateMonitor();
        await monitor.StartAsync();
        _clock.Advance(13);
        _signals.Start("B", 13);
        for (var i = 0; i < 3; i++)
        {
            _clock.Advance(3);
            await monitor.ReconcileAsync();
        }
        Assert.Empty(monitor.Sessions);
        _history.NotLoaded = false;
        _history.Turns = [Turn("B", status, 13, 70)];
        _clock.Advance(60);
        await monitor.ReconcileAsync();
        if (expected == CodexTurnStatus.Interrupted)
        {
            Assert.Empty(monitor.Sessions);
            Assert.Empty(Store.Load());
            return;
        }
        Assert.Equal(new CodexSessionActivity(Session, "B", expected, At(70)), Assert.Single(monitor.Sessions));
        Assert.Equal(new ActivityReminder(Session, "B", expected, At(70).UtcTicks), Assert.Single(Store.Load()));
    }

    [Theory]
    [InlineData(ActivityHookSetupState.HooksDisabled, false)]
    [InlineData(ActivityHookSetupState.InstalledStatusUnavailable, true)]
    public async Task OnlyATemporaryTrustOutageReplaysMissedResults(ActivityHookSetupState gap, bool show)
    {
        var setup = new Setup();
        var recovery = new LocalActivityRecovery(_home.FullName, setup);
        var hooks = Path.Combine(_home.FullName, "hooks.json");
        File.WriteAllText(hooks, "{}");
        Assert.Empty(await recovery.ReadAsync(Epoch.UtcDateTime, default));
        setup.State = gap;
        File.SetLastWriteTimeUtc(hooks, At(1).UtcDateTime);
        Assert.Empty(await recovery.ReadAsync(Epoch.UtcDateTime, default));
        var logs = _home.CreateSubdirectory("sessions");
        File.WriteAllLines(Path.Combine(logs.FullName, $"rollout-test-{Session}.jsonl"),
        [
            JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = Session } }),
            Event("task_started", 13), Event("task_complete", 16)
        ]);
        setup.State = ActivityHookSetupState.Active;
        File.SetLastWriteTimeUtc(hooks, At(20).UtcDateTime);
        var events = await recovery.ReadAsync(Epoch.UtcDateTime, default);
        Assert.Equal(!show, events[^1].Recovered);

        // A different session at the end of the batch signals that even a hidden Stop was processed.
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IReadOnlyList<CodexActivitySignal> batch =
            [.. events, new(CodexActivitySignalKind.TurnStarted, "other", "other", At(21).UtcTicks)];
        await using var monitor = CreateMonitor((_, _) => Task.FromResult(Interlocked.Exchange(ref batch, [])));
        monitor.SessionsChanged += sessions =>
        {
            if (sessions.Any(s => s.SessionId == "other")) processed.TrySetResult();
        };
        await monitor.StartAsync();
        await processed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await monitor.ReconcileAsync();
        Assert.Equal(show, monitor.Sessions.Any(s => s.SessionId == Session));
        Assert.Equal(show, Store.Load().Any(r => r.SessionId == Session));

        static string Event(string type, int seconds) => JsonSerializer.Serialize(new
        {
            timestamp = At(seconds), type = "event_msg", payload = new { type, turn_id = "B" }
        });
    }

    private static object Turn(string id, string status, int start, int? end) => new
    {
        id, status, startedAt = At(start).ToUnixTimeSeconds(),
        completedAt = end is int seconds ? At(seconds).ToUnixTimeSeconds() : (long?)null
    };

    private sealed class History : ICodexAppServerSession
    {
        public object[] Turns { get; set; } = [Turn("B", "completed", 13, 16), Turn("A", "failed", 10, 12)];
        public bool NotLoaded { get; set; }
        public bool Read { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Release { get; set; }
        public event EventHandler<string>? NotificationReceived { add { } remove { } }
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }

        public async Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken cancellationToken)
        {
            if (method == "thread/list")
            {
                var receipt = new { revision = "1", firstUnread = Read ? null : new { type = "threadStart" } };
                return JsonSerializer.SerializeToElement(new
                    { readStates = new Dictionary<string, object> { [Session] = receipt } });
            }
            Assert.Equal("thread/turns/list", method);
            if (NotLoaded) throw new InvalidOperationException($"Codex app-server error -32600: thread not loaded: {Session}");
            Entered.TrySetResult();
            if (Release is not null) await Release.Task.WaitAsync(cancellationToken);
            return JsonSerializer.SerializeToElement(new { data = Turns });
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Signals : ICodexActivitySignalSource
    {
        public event Action<CodexActivitySignal>? SignalReceived;
        public void Start(string turn, int time) =>
            SignalReceived?.Invoke(new(CodexActivitySignalKind.TurnStarted, Session, turn, At(time).UtcTicks));
        public void Request(string turn, int time) =>
            SignalReceived?.Invoke(new(CodexActivitySignalKind.PermissionRequested, Session, turn, At(time).UtcTicks));
        public void Stop(string turn, int time, bool recovered = false) =>
            SignalReceived?.Invoke(new(CodexActivitySignalKind.TurnStopped, Session, turn, At(time).UtcTicks, recovered));
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void AcknowledgeCompletion(CodexActivitySignal start) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Setup : IActivityHookSetupService
    {
        public ActivityHookSetupState State { get; set; } = ActivityHookSetupState.Active;
        public Task<ActivityHookSetupStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ActivityHookSetupStatus(State));
        public ActivityHookChangePreview PrepareChange(ActivityHookChangeKind kind) => throw new NotSupportedException();
        public void ApplyChange(ActivityHookChangePreview preview) => throw new NotSupportedException();
    }

    public void Dispose() => _home.Delete(recursive: true);
}
