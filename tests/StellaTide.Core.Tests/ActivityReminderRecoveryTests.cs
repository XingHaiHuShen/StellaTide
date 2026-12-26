using StellaTide.Application;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

public sealed class ActivityReminderRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("StellaTide.Tests.ReminderRecovery.");
    private string StatePath => Path.Combine(_root.FullName, "data", "activity-reminders.json");
    private static ActivityReminder Saved(string session) =>
        new(session, "old-" + session, CodexTurnStatus.Failed, DateTime.UtcNow.AddMinutes(-5).Ticks);

    [Fact]
    public void DistinguishesMissingMalformedAndInaccessibleSnapshots()
    {
        IActivityReminderStore store = new ActivityReminderStore(StatePath);
        Assert.Equal(ReminderReadStatus.Missing, store.ReadSnapshot().Status);
        Assert.True(store.TrySave([]));
        Assert.Equal(ReminderReadStatus.Loaded, store.ReadSnapshot().Status);
        IActivityReminderStore locked = new ActivityReminderStore(StatePath, _ => throw new IOException());
        IActivityReminderStore denied = new ActivityReminderStore(StatePath, _ => throw new UnauthorizedAccessException());
        Assert.Equal(ReminderReadStatus.Unavailable, locked.ReadSnapshot().Status);
        Assert.Equal(ReminderReadStatus.Rejected, denied.ReadSnapshot().Status);
        Assert.False(locked.TrySave([]));
        Assert.False(denied.TrySave([]));
        File.WriteAllText(StatePath, "{");
        Assert.Equal(ReminderReadStatus.Invalid, store.ReadSnapshot().Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedWriteIsRetriedOnTheNextPollOrCleanExit(bool exitImmediately)
    {
        var blocked = false;
        var store = new ActivityReminderStore(StatePath, path => blocked ? throw new IOException() : File.OpenRead(path));
        store.Save([]);
        var source = new Source();
        await using (var monitor = source.Create(store))
        {
            await monitor.StartAsync();
            blocked = true;
            source.Start("new");
            await monitor.ReconcileAsync();
            Assert.Equal(CodexTurnStatus.Completed, Assert.Single(monitor.Sessions).Status);
            blocked = false;
            Assert.Empty(store.Load());
            if (!exitImmediately)
            {
                await monitor.ReconcileAsync();
                Assert.Equal("new", Assert.Single(store.Load()).SessionId);
            }
        }
        Assert.Equal("new", Assert.Single(new ActivityReminderStore(StatePath).Load()).SessionId);
    }

    [Fact]
    public async Task UrgentStopChecksDoNotHammerABlockedStore()
    {
        var blocked = false;
        var writes = 0;
        var store = new ActivityReminderStore(StatePath, path =>
        {
            if (!blocked) return File.OpenRead(path);
            Interlocked.Increment(ref writes);
            throw new IOException();
        });
        store.Save([]);
        var source = new Source();
        await using var monitor = source.Create(store);
        await monitor.StartAsync();
        blocked = true;
        source.Start("first");
        await monitor.ReconcileAsync();
        Assert.Equal(1, writes);

        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.SessionsChanged += sessions =>
        {
            if (sessions.Any(item => item.SessionId == "second" && item.Status == CodexTurnStatus.Completed))
                settled.TrySetResult();
        };
        source.Start("second");
        source.ReplayStop(Saved("second") with { TurnId = "new-second" }, live: true);
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await monitor.ReconcileAsync();
        Assert.Equal(2, writes); // One attempt per regular pass, none for the urgent check.
        blocked = false;
        await monitor.ReconcileAsync();
        Assert.Equal(["first", "second"], store.Load().Select(item => item.SessionId));
    }

    [Fact]
    public async Task AnIdleMonitorRecoversWithoutAnotherSignalOrManualRefresh()
    {
        var keep = Saved("keep");
        new ActivityReminderStore(StatePath).Save([keep]);
        var first = true;
        var store = new ActivityReminderStore(StatePath, path =>
        {
            if (!first) return File.OpenRead(path);
            first = false;
            throw new IOException();
        });
        var source = new Source();
        var displayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var monitor = new CodexActivityMonitor(source, source, TimeSpan.FromMilliseconds(50),
            readStateReader: source, reminderStore: store);
        monitor.SessionsChanged += sessions =>
        {
            if (sessions.Any(item => item.TurnId == keep.TurnId)) displayed.TrySetResult();
        };
        await monitor.StartAsync();
        await displayed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(keep.TurnId, Assert.Single(monitor.Sessions).TurnId);
    }

    [Fact]
    public async Task RetryingAFailedClearUsesTheLatestStateAndDoesNotReloadTheOldSnapshot()
    {
        var blocked = false;
        var store = new ActivityReminderStore(StatePath, path => blocked ? throw new IOException() : File.OpenRead(path));
        var source = new Source();
        await using var monitor = source.Create(store);
        await monitor.StartAsync();
        source.Start("dismissed");
        await monitor.ReconcileAsync();
        Assert.Equal("dismissed", Assert.Single(store.Load()).SessionId);
        blocked = true;
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        blocked = false;
        Assert.Equal("dismissed", Assert.Single(store.Load()).SessionId);
        source.Start("new");
        await monitor.ReconcileAsync();
        Assert.Equal("new", Assert.Single(store.Load()).SessionId);
    }

    [Fact]
    public async Task ADelayedLoadMergesUnrelatedResultsWithoutReplayingReadOrReplacedTurns()
    {
        var blocked = true;
        var store = new ActivityReminderStore(StatePath, path => blocked ? throw new IOException() : File.OpenRead(path));
        var keep = Saved("keep");
        store.Save([keep, Saved("read"), Saved("bridge"), Saved("running"), Saved("new"), Saved("dismissed")]);
        var source = new Source();
        var bridge = new ActivityBridgeSnapshot([], (id, _, _) => id == "bridge");
        await using var monitor = source.Create(store, () => bridge);
        var displayed = new List<string>();
        monitor.SessionsChanged += sessions => displayed.AddRange(sessions.Select(session => session.TurnId));
        await monitor.StartAsync();
        source.ReplayStop(keep);
        source.Start("running");
        source.Start("new");
        source.Start("dismissed");
        await monitor.ReconcileAsync();
        await monitor.ReconcileAsync();
        Assert.DoesNotContain(monitor.Sessions, item => item.SessionId == "dismissed");
        blocked = false;
        Assert.Equal(6, store.Load().Count);
        await monitor.ReconcileAsync();
        Assert.Equal(["keep", "new", "running"], monitor.Sessions.Select(item => item.SessionId).Order());
        Assert.DoesNotContain(displayed, id => id.StartsWith("old-", StringComparison.Ordinal) && id != keep.TurnId);
        Assert.Equal(["keep", "new"], store.Load().Select(item => item.SessionId).Order());
        Assert.Contains(keep, store.Load());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AnotherBridgeWaitTakesPriorityWithoutDeletingTheReminder(bool delayed, bool sessionEnded)
    {
        var blocked = delayed;
        var store = new ActivityReminderStore(StatePath, path => blocked ? throw new IOException() : File.OpenRead(path));
        var saved = Saved("wait");
        store.Save([saved]);
        var bridge = new ActivityBridgeSnapshot([new("wait", "question", false, true)], (_, _, _) => false);
        var source = new Source();
        await using var monitor = source.Create(store, () => bridge);
        await monitor.StartAsync();
        blocked = false;
        await monitor.ReconcileAsync();
        Assert.Equal(new CodexSessionActivity("wait", "question", CodexTurnStatus.WaitingForAnswer),
            Assert.Single(monitor.Sessions));
        Assert.Equal(saved, Assert.Single(store.Load()));
        if (sessionEnded)
        {
            source.End("wait");
            Assert.Equal(saved.TurnId, Assert.Single(monitor.Sessions).TurnId);
        }
        bridge = ActivityBridgeSnapshot.Empty;
        monitor.RefreshBridge();
        Assert.Equal(saved.TurnId, Assert.Single(monitor.Sessions).TurnId);
    }

    [Theory]
    [InlineData(false, -30, false)]
    [InlineData(false, 30, false)]
    [InlineData(true, -30, false)]
    [InlineData(true, 0, false)]
    [InlineData(true, 30, false)]
    [InlineData(false, 30, true)]
    [InlineData(true, 30, true)]
    [InlineData(true, 0, true)]
    [InlineData(true, -30, true)]
    public async Task OnlyANewerConfirmedEndCanRetireAResultAfterAReadLock(bool live, int endedSecondsLater, bool superseded)
    {
        var blocked = true;
        var store = new ActivityReminderStore(StatePath, path => blocked ? throw new IOException() : File.OpenRead(path));
        var saved = Saved("keep");
        store.Save([saved]);
        var end = new DateTimeOffset(saved.TimestampTicks, TimeSpan.Zero).AddSeconds(endedSecondsLater);
        var source = new Source
        {
            Observation = new(CodexTurnStatus.Completed, end) { Superseded = superseded },
            ReceiptsUnavailable = true
        };
        await using var monitor = source.Create(store);
        await monitor.StartAsync();
        source.ReplayStop(saved with { TurnId = "other", TimestampTicks = saved.TimestampTicks + TimeSpan.TicksPerMinute }, live);
        await monitor.ReconcileAsync();
        blocked = false;
        await monitor.ReconcileAsync();
        if (endedSecondsLater > 0)
        {
            Assert.Empty(monitor.Sessions);
            Assert.Empty(store.Load());
        }
        else
        {
            Assert.Equal(saved.TurnId, Assert.Single(monitor.Sessions).TurnId);
            Assert.Equal(saved, Assert.Single(store.Load()));
        }
    }

    [Theory]
    [InlineData(CodexTurnStatus.Completed)]
    [InlineData(CodexTurnStatus.Interrupted)]
    public async Task ANewerStopWithoutANewReminderRetiresAnOlderResultDuringTheLock(CodexTurnStatus status)
    {
        var blocked = true;
        var store = new ActivityReminderStore(StatePath, path => blocked ? throw new IOException() : File.OpenRead(path));
        var saved = Saved("keep");
        store.Save([saved]);
        var source = new Source();
        var bridge = new ActivityBridgeSnapshot([], (_, turn, _) => turn == "other");
        await using var monitor = source.Create(store, () => bridge);
        await monitor.StartAsync();
        source.Observation = new(status, DateTimeOffset.UtcNow);
        source.ReplayStop(saved with { TurnId = "other" }, live: true);
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        blocked = false;
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        Assert.Empty(store.Load());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    public async Task AnUnverifiedOlderStartDoesNotEraseAConfirmedOutcome(bool delayed, bool sameTurn, bool stopped)
    {
        var blocked = delayed;
        var store = new ActivityReminderStore(StatePath, path => blocked ? throw new IOException() : File.OpenRead(path));
        var keep = Saved("keep");
        store.Save([keep]);
        var source = new Source { Observation = new(CodexTurnStatus.Unknown) };
        await using var monitor = source.Create(store);
        await monitor.StartAsync();
        var earlier = sameTurn ? keep : keep with { TurnId = "earlier" };
        source.ReplayStart(earlier);
        if (stopped) source.ReplayStop(earlier);
        await monitor.ReconcileAsync();
        blocked = false;
        await monitor.ReconcileAsync();
        Assert.Equal(keep.Status, Assert.Single(monitor.Sessions).Status);
        Assert.Equal(keep, Assert.Single(store.Load()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExitNeverOverwritesAnUnreadableSnapshotAndMergesIfAccessReturns(bool unlock)
    {
        var blocked = true;
        var store = new ActivityReminderStore(StatePath, path =>
            blocked ? throw new UnauthorizedAccessException() : File.OpenRead(path));
        var keep = Saved("keep");
        store.Save([keep]);
        var source = new Source();
        await using (var monitor = source.Create(store))
        {
            await monitor.StartAsync();
            source.Start("new");
            await monitor.ReconcileAsync();
            blocked = !unlock;
        }
        var loaded = new ActivityReminderStore(StatePath).Load();
        Assert.Contains(keep, loaded);
        Assert.Equal(unlock, loaded.Any(item => item.SessionId == "new"));
    }

    [Fact]
    public async Task CorruptSnapshotCanBeReplacedByANewVerifiedResult()
    {
        var store = new ActivityReminderStore(StatePath);
        store.Save([]);
        File.WriteAllText(StatePath, "{");
        var source = new Source();
        await using var monitor = source.Create(store);
        await monitor.StartAsync();
        source.Start("new");
        await monitor.ReconcileAsync();
        Assert.Equal("new", Assert.Single(store.Load()).SessionId);
    }

    private sealed class Source : ICodexActivitySignalSource, ICodexTurnCompletionReader, ICodexReadStateReader
    {
        public CodexTurnObservation? Observation { get; set; }
        public bool ReceiptsUnavailable { get; init; }
        public event Action<CodexActivitySignal>? SignalReceived;
        public CodexActivityMonitor Create(IActivityReminderStore store, Func<ActivityBridgeSnapshot>? bridge = null) =>
            new(this, this, TimeSpan.FromHours(1), readStateReader: this, reminderStore: store, readBridge: bridge);
        public void Start(string session) =>
            SignalReceived?.Invoke(new(CodexActivitySignalKind.TurnStarted, session, "new-" + session, DateTime.UtcNow.Ticks));
        public void End(string session) =>
            SignalReceived?.Invoke(new(CodexActivitySignalKind.SessionEnded, session, TimestampTicks: DateTime.UtcNow.Ticks));
        public void ReplayStart(ActivityReminder result) =>
            SignalReceived?.Invoke(new(CodexActivitySignalKind.TurnStarted, result.SessionId, result.TurnId,
                result.TimestampTicks - TimeSpan.TicksPerMinute, Recovered: true));
        public void ReplayStop(ActivityReminder result, bool live = false) =>
            SignalReceived?.Invoke(new(CodexActivitySignalKind.TurnStopped, result.SessionId, result.TurnId,
                live ? DateTime.UtcNow.Ticks : result.TimestampTicks, Recovered: !live));
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void AcknowledgeCompletion(CodexActivitySignal start) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<CodexTurnObservation> ReadStatusAsync(string sessionId, string turnId, CancellationToken cancellationToken) =>
            Task.FromResult(Observation ?? (sessionId == "running" ? new CodexTurnObservation(CodexTurnStatus.Running) :
                new CodexTurnObservation(CodexTurnStatus.Completed, DateTimeOffset.UtcNow)));
        public Task<IReadOnlyDictionary<string, CodexReadState>> ReadAsync(
            IReadOnlyCollection<string> sessionIds, CancellationToken cancellationToken) =>
            ReceiptsUnavailable ? throw new IOException() :
                Task.FromResult<IReadOnlyDictionary<string, CodexReadState>>(sessionIds.ToDictionary(id => id,
                    id => id is "read" or "dismissed" ? CodexReadState.Read : CodexReadState.Unread));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
