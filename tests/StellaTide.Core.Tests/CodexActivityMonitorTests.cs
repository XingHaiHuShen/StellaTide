using StellaTide.Application;

namespace StellaTide.Tests;

public sealed class CodexActivityMonitorTests
{
    [Fact]
    public async Task RecoveredAndTimedOutTurnsBecomeRunningOnExplicitEvidence()
    {
        await using var source = new FakeSignalSource();
        var result = CodexTurnStatus.Unknown;
        var fail = false;
        var reader = new FakeCompletionReader((_, _, _) => fail
            ? Task.FromException<CodexTurnStatus>(new TimeoutException())
            : Task.FromResult(result));
        await using var monitor = new CodexActivityMonitor(source, reader);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "turn", 1, true));
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.Unknown, Assert.Single(monitor.Sessions).Status);
        result = CodexTurnStatus.Running;
        await monitor.ReconcileAsync();
        Assert.False(monitor.IsUncertain);
        Assert.Equal(CodexTurnStatus.Running, Assert.Single(monitor.Sessions).Status);

        fail = true;
        await monitor.ReconcileAsync();
        Assert.True(monitor.IsUncertain);
        fail = false;
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.Running, Assert.Single(monitor.Sessions).Status);
        result = CodexTurnStatus.Unknown;
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.Running, Assert.Single(monitor.Sessions).Status);
    }

    [Theory]
    [InlineData(CodexTurnStatus.Completed)]
    [InlineData(CodexTurnStatus.Failed)]
    [InlineData(CodexTurnStatus.Interrupted)]
    public async Task RecoveryAcknowledgesOldTerminalTurnsWithoutReplayingAlerts(CodexTurnStatus result)
    {
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(result));
        await using var monitor = new CodexActivityMonitor(source, reader);
        var shown = new List<CodexTurnStatus>();
        monitor.SessionsChanged += sessions => shown.AddRange(sessions.Select(s => s.Status));
        await monitor.StartAsync();
        var start = new CodexActivitySignal(CodexActivitySignalKind.TurnStarted, "s", "t", 42, true);
        source.Publish(start);
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        Assert.All(shown, status => Assert.Equal(CodexTurnStatus.Unknown, status));
        Assert.Equal(start, Assert.Single(source.Confirmed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SupersededHistoryCannotRetireLivePipeOrFileStarts(bool recovered)
    {
        var clock = new ManualClock();
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Unknown), superseded: true);
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1), clock: clock);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", clock.GetUtcNow().UtcTicks, recovered));
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.Running, Assert.Single(monitor.Sessions).Status);
        Assert.Empty(source.Confirmed);
    }

    [Fact]
    public async Task LogRecoveryAloneDoesNotQualifyAsASavedHookStart()
    {
        var fromLog = new CodexActivitySignal(CodexActivitySignalKind.TurnStarted, "s", "one", 20, true);
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Unknown), superseded: true);
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1),
            readLocalEvents: (_, _) => Task.FromResult<IReadOnlyList<CodexActivitySignal>>([fromLog]));
        monitor.SessionsChanged += sessions =>
        {
            if (sessions.Count > 0) restored.TrySetResult();
        };
        await monitor.StartAsync();
        await restored.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await monitor.ReconcileAsync();
        Assert.True(monitor.IsUncertain);
        Assert.Empty(source.Confirmed);

        var saved = fromLog with { TimestampTicks = 10 };
        source.Publish(saved);
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        Assert.Equal(saved, Assert.Single(source.Confirmed));
    }

    [Fact]
    public async Task SupersededHistoryCannotClearAConfirmedRunningTurnAfterATimeout()
    {
        await using var source = new FakeSignalSource();
        var result = Task.FromResult(CodexTurnStatus.Running);
        var reader = new FakeCompletionReader((_, _, _) => result, superseded: true);
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1));
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", 10, true));
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.Running, Assert.Single(monitor.Sessions).Status);
        result = Task.FromException<CodexTurnStatus>(new TimeoutException());
        await monitor.ReconcileAsync();
        result = Task.FromResult(CodexTurnStatus.Unknown);
        await monitor.ReconcileAsync();
        Assert.True(monitor.IsUncertain);
        Assert.Empty(source.Confirmed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BridgeWaitArrivingDuringHistoryLookupProtectsOnlyItsOwnTurn(bool approval)
    {
        var bridge = ActivityBridgeSnapshot.Empty;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<CodexTurnStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, token) =>
        {
            entered.TrySetResult();
            return result.Task.WaitAsync(token);
        }, superseded: true);
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1), readBridge: () => bridge);
        await monitor.StartAsync();
        var start = new CodexActivitySignal(CodexActivitySignalKind.TurnStarted, "s", "one", 10, true);
        source.Publish(start);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        bridge = BridgeQuestion(approval);
        monitor.RefreshBridge();
        result.SetResult(CodexTurnStatus.Unknown);
        await monitor.ReconcileAsync();
        Assert.Equal(approval ? CodexTurnStatus.WaitingForApproval : CodexTurnStatus.WaitingForAnswer,
            Assert.Single(monitor.Sessions).Status);
        Assert.Empty(source.Confirmed);

        bridge = new([new("s", "two", Approval: true, Question: false)], (_, _, _) => false);
        monitor.RefreshBridge();
        await monitor.ReconcileAsync();
        Assert.Equal(start, Assert.Single(source.Confirmed));
        source.Publish(start);
        Assert.Equal(new CodexSessionActivity("s", "two", CodexTurnStatus.WaitingForApproval),
            Assert.Single(monitor.Sessions));
    }

    [Fact]
    public async Task SupersededHistoryCannotClearARecoveredQuestionOrLiveApproval()
    {
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Unknown), superseded: true);
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1));
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", 10, true) { QuestionsPending = true });
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Assert.Single(monitor.Sessions).Status);
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "s", "one", 20));
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
        Assert.Empty(source.Confirmed);
    }

    [Theory]
    [InlineData(CodexTurnStatus.Completed)]
    [InlineData(CodexTurnStatus.Failed)]
    [InlineData(CodexTurnStatus.Interrupted)]
    public async Task StopCanPrecedeRecordedResultAndDoesNotImplySuccess(CodexTurnStatus result)
    {
        await using var source = new FakeSignalSource();
        var outcome = CodexTurnStatus.Unknown;
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(outcome));
        await using var monitor = new CodexActivityMonitor(source, reader);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "t"));
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "t"));
        Assert.False(monitor.IsActive);
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        outcome = CodexTurnStatus.Running;
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        outcome = result;
        await monitor.ReconcileAsync();
        Assert.False(monitor.IsActive);
        if (result == CodexTurnStatus.Interrupted)
        {
            Assert.Empty(monitor.Sessions);
        }
        else
        {
            Assert.Equal(new CodexSessionActivity("s", "t", result), Assert.Single(monitor.Sessions));
        }
        Assert.Single(source.Confirmed);
    }

    [Fact]
    public async Task FreshStopWithoutAStartCanShowAConfirmedResultWithoutEverReportingRunning()
    {
        var clock = new ManualClock();
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Completed), clock.GetUtcNow());
        await using var monitor = new CodexActivityMonitor(source, reader, clock: clock);
        var active = new List<bool>();
        monitor.ActivityChanged += active.Add;
        await monitor.StartAsync();
        var ticks = clock.GetUtcNow().UtcTicks;
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "short", ticks));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "short", ticks - 1));
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.Completed, Assert.Single(monitor.Sessions).Status);
        Assert.Empty(active);
        Assert.Empty(source.Confirmed);

        clock.Advance(TimeSpan.FromSeconds(4));
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "short", ticks + 1));
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "other", "old", ticks - 1, true));
        await monitor.ReconcileAsync();
        Assert.Equal("short", Assert.Single(monitor.Sessions).TurnId);
    }

    [Fact]
    public async Task ANewStopWithoutItsStartReplacesAnUnreadResultButLateOldStopsDoNot()
    {
        var clock = new ManualClock();
        var ticks = clock.GetUtcNow().UtcTicks;
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, turn, _) => Task.FromResult(
            turn == "old" ? CodexTurnStatus.Completed : CodexTurnStatus.Failed));
        await using var monitor = new CodexActivityMonitor(source, reader, clock: clock);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "old", ticks));
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.Completed, Assert.Single(monitor.Sessions).Status);
        clock.Advance(TimeSpan.FromSeconds(2));
        reader.CompletedAt = clock.GetUtcNow();
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "new", clock.GetUtcNow().UtcTicks));
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.Failed, Assert.Single(monitor.Sessions).Status);
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "old", clock.GetUtcNow().UtcTicks + 1));
        await monitor.ReconcileAsync();
        Assert.Equal("new", Assert.Single(monitor.Sessions).TurnId);
    }

    [Theory]
    [InlineData(CodexTurnStatus.Unknown)]
    [InlineData(CodexTurnStatus.Completed)]
    public async Task DelayedStartOfNextTurnSurvivesLaterStopOfPreviousTurn(CodexTurnStatus previousStatus)
    {
        var clock = new ManualClock();
        var ticks = clock.GetUtcNow().UtcTicks;
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, turn, _) => Task.FromResult(
            turn == "previous" ? previousStatus : CodexTurnStatus.Running));
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1), clock: clock);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "previous", ticks));
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "previous", ticks + 2));
        await monitor.ReconcileAsync();

        // The previous Stop arrived first, but only its own turn ended.
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "next", ticks + 1));
        var next = new CodexSessionActivity("s", "next", CodexTurnStatus.Running);
        Assert.Equal(next, Assert.Single(monitor.Sessions));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "previous", ticks));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "older", ticks - 1));
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "previous", ticks + 3));
        Assert.Equal(next, Assert.Single(monitor.Sessions));
    }

    [Fact]
    public async Task StopTriggersImmediateResultLookupWithoutWaitingForPeriodicTick()
    {
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Completed));
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1));
        var notice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.SessionsChanged += sessions =>
        {
            if (sessions.Any(t => t.Status == CodexTurnStatus.Completed))
            {
                notice.TrySetResult();
            }
        };
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "t"));
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "t"));
        await notice.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(monitor.IsActive);
    }

    [Fact]
    public async Task ConcurrentSessionsKeepAlertsUntilTheirIndividualReceiptsSayRead()
    {
        var clock = new ManualClock();
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((id, _, _) => Task.FromResult(id switch
        {
            "a" => CodexTurnStatus.Completed,
            "b" => CodexTurnStatus.Failed,
            "c" => CodexTurnStatus.Interrupted,
            _ => CodexTurnStatus.Running
        }));
        var states = new Dictionary<string, CodexReadState>
        {
            ["a"] = CodexReadState.Unread,
            ["b"] = CodexReadState.Unavailable
        };
        var receipts = new FakeReadStateReader((ids, _) =>
        {
            Assert.DoesNotContain("c", ids);
            Assert.DoesNotContain("d", ids);
            return Task.FromResult<IReadOnlyDictionary<string, CodexReadState>>(states);
        });
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1), clock: clock,
            readStateReader: receipts);
        await monitor.StartAsync();
        foreach (var id in new[] { "a", "b", "c", "d" })
        {
            source.Publish(new(CodexActivitySignalKind.TurnStarted, id, "turn"));
        }
        await monitor.ReconcileAsync();
        Assert.Equal([CodexTurnStatus.Completed, CodexTurnStatus.Failed, CodexTurnStatus.Running],
            monitor.Sessions.Select(t => t.Status));
        clock.Advance(TimeSpan.FromMinutes(30));
        await monitor.ReconcileAsync();
        Assert.Equal(3, monitor.Sessions.Count);
        states["a"] = CodexReadState.Read;
        await monitor.ReconcileAsync();
        Assert.Equal(["b", "d"], monitor.Sessions.Select(s => s.SessionId));
        states["b"] = CodexReadState.Read;
        await monitor.ReconcileAsync();
        Assert.Equal("d", Assert.Single(monitor.Sessions).SessionId);
        Assert.True(monitor.IsActive);
    }

    [Fact]
    public async Task AFailedReadCheckOrMissingReceiptKeepsTheDotUntilTheNextTurn()
    {
        var clock = new ManualClock();
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Failed));
        var calls = 0;
        var receipts = new FakeReadStateReader((_, _) => ++calls == 1
            ? throw new InvalidOperationException("sensitive")
            : Task.FromResult<IReadOnlyDictionary<string, CodexReadState>>(new Dictionary<string, CodexReadState>()));
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1),
            clock: clock, readStateReader: receipts);
        var logs = new List<string>();
        monitor.DiagnosticMessage += (_, text) => logs.Add(text);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", 1));
        await monitor.ReconcileAsync();
        await monitor.ReconcileAsync();
        clock.Advance(TimeSpan.FromMinutes(10));
        source.Publish(new(CodexActivitySignalKind.SessionEnded, "s", TimestampTicks: 3));
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.Failed, Assert.Single(monitor.Sessions).Status);
        Assert.False(monitor.IsActive);
        Assert.Equal(2, calls);
        Assert.DoesNotContain(logs, text => text.Contains("sensitive", StringComparison.Ordinal));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "two", 4));
        Assert.Equal(new CodexSessionActivity("s", "two", CodexTurnStatus.Running), Assert.Single(monitor.Sessions));
    }

    [Fact]
    public async Task LateReceiptCannotClearANewerTurn()
    {
        await using var source = new FakeSignalSource();
        var reply = new TaskCompletionSource<IReadOnlyDictionary<string, CodexReadState>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Completed));
        var receipts = new FakeReadStateReader((_, _) => reply.Task);
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1), readStateReader: receipts);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", 1));
        await monitor.ReconcileAsync();
        var check = monitor.ReconcileAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "two", 2));
        reply.SetResult(new Dictionary<string, CodexReadState> { ["s"] = CodexReadState.Read });
        await check;
        Assert.Equal(new CodexSessionActivity("s", "two", CodexTurnStatus.Running), Assert.Single(monitor.Sessions));
    }

    [Fact]
    public async Task OneReceiptBatchPublishesOnlyTheFinalReminderList()
    {
        var store = new MemoryReminders();
        store.Save(Enumerable.Range(0, 500).Select(i => new ActivityReminder(
            $"session-{i}", "turn", i % 2 == 0 ? CodexTurnStatus.Completed : CodexTurnStatus.Failed,
            DateTime.UtcNow.Ticks)).ToArray());
        var states = new Dictionary<string, CodexReadState> { ["session-0"] = CodexReadState.Read };
        var receipts = new FakeReadStateReader((_, _) =>
            Task.FromResult<IReadOnlyDictionary<string, CodexReadState>>(states));
        var reader = new FakeCompletionReader((_, _, _) => throw new InvalidOperationException());
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1),
            readStateReader: receipts, reminderStore: store);
        var counts = new List<int>();
        monitor.SessionsChanged += sessions => counts.Add(sessions.Count);
        await monitor.StartAsync();
        await monitor.ReconcileAsync();
        Assert.Equal([499], counts);
        Assert.Equal(store.Load().Select(r => r.SessionId), monitor.Sessions.Select(s => s.SessionId));

        await monitor.ReconcileAsync();
        Assert.Equal([499], counts);
        foreach (var reminder in store.Load()) states[reminder.SessionId] = CodexReadState.Read;
        await monitor.ReconcileAsync();
        Assert.Equal([499, 0], counts);
        Assert.Empty(store.Load());
    }

    [Fact]
    public async Task RestartRechecksOnlyTrackedResultsBeforeShowingAnUnreadReminder()
    {
        var store = new MemoryReminders();
        var reader = new FakeCompletionReader((id, _, _) =>
            Task.FromResult(id == "s" ? CodexTurnStatus.Completed : CodexTurnStatus.Failed));
        var states = new Dictionary<string, CodexReadState>();
        var receipts = new FakeReadStateReader((_, _) =>
            Task.FromResult<IReadOnlyDictionary<string, CodexReadState>>(states));
        await using (var source = new FakeSignalSource())
        await using (var first = new CodexActivityMonitor(source, reader, readStateReader: receipts, reminderStore: store))
        {
            await first.StartAsync();
            source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", 10));
            source.Publish(new(CodexActivitySignalKind.TurnStarted, "t", "two", 20));
            await first.ReconcileAsync();
            Assert.Equal(2, store.Load().Count);
        }
        states["s"] = CodexReadState.Read;
        states["t"] = CodexReadState.Unread;
        await using var restartedSource = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(restartedSource, reader, readStateReader: receipts, reminderStore: store);
        var displayed = new List<string>();
        monitor.SessionsChanged += sessions => displayed.AddRange(sessions.Select(s => s.SessionId));
        await monitor.StartAsync();
        await monitor.ReconcileAsync();
        Assert.Equal(["t"], displayed);
        Assert.False(monitor.IsActive);
        Assert.Equal("two", Assert.Single(store.Load()).TurnId);
        states["t"] = CodexReadState.Read;
        await monitor.ReconcileAsync();
        Assert.Empty(store.Load());
        Assert.Empty(monitor.Sessions);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(357, 357)]
    [InlineData(4000, 0)]
    public async Task ResultUsesConfirmedEndEvenWhenStopIsMissingOrDelayed(int? stopDelayMs, int expectedFractionMs)
    {
        var clock = new ManualClock();
        var started = clock.GetUtcNow();
        var completed = DateTimeOffset.FromUnixTimeSeconds(started.AddHours(2).ToUnixTimeSeconds());
        var store = new MemoryReminders();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Completed), completed);
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(6),
            clock: clock, reminderStore: store);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "long", started.UtcTicks));
        clock.Advance(TimeSpan.FromHours(2) + TimeSpan.FromSeconds(5));
        if (stopDelayMs is { } delay)
        {
            source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "long", completed.AddMilliseconds(delay).UtcTicks));
        }
        await monitor.ReconcileAsync();

        var expected = completed.AddMilliseconds(expectedFractionMs);
        Assert.Equal(expected, Assert.Single(monitor.Sessions).ResultAt);
        Assert.Equal(expected.UtcTicks, Assert.Single(store.Load()).TimestampTicks);
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "next", clock.GetUtcNow().UtcTicks));
        Assert.Null(Assert.Single(monitor.Sessions).ResultAt);
    }

    [Theory]
    [InlineData(CodexTurnStatus.Completed, CodexReadState.Unread)]
    [InlineData(CodexTurnStatus.Failed, CodexReadState.Unavailable)]
    public async Task RestartKeepsOriginalResultAgeUntilTheMatchingBridgeReceiptArrives(
        CodexTurnStatus status, CodexReadState readState)
    {
        var finished = new DateTimeOffset(2026, 1, 1, 23, 3, 15, TimeSpan.FromHours(8));
        var store = new MemoryReminders();
        store.Save([new("s", "previous", status, finished.UtcTicks)]);
        var bridge = ActivityBridgeSnapshot.Empty;
        var receipts = new FakeReadStateReader((_, _) => Task.FromResult<IReadOnlyDictionary<string, CodexReadState>>(
            new Dictionary<string, CodexReadState> { ["s"] = readState }));
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Unknown));
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1),
            readStateReader: receipts, reminderStore: store, readBridge: () => bridge);
        await monitor.StartAsync();
        await monitor.ReconcileAsync();
        Assert.False(monitor.IsActive);
        Assert.Equal(new CodexSessionActivity("s", "previous", status, finished), Assert.Single(monitor.Sessions));

        bridge = BridgeReceipt("s", "previous", status);
        monitor.RefreshBridge();
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        Assert.Empty(store.Load());
    }

    [Fact]
    public async Task NewerTurnStoppedWhileClosedClearsSavedReminderWithoutReplayingHistory()
    {
        var clock = new ManualClock();
        var ticks = clock.GetUtcNow().UtcTicks;
        var store = new MemoryReminders();
        store.Save([new("s", "saved", CodexTurnStatus.Failed, ticks - 4)]);
        var receipts = new FakeReadStateReader((_, _) => Task.FromResult<IReadOnlyDictionary<string, CodexReadState>>(
            new Dictionary<string, CodexReadState> { ["s"] = CodexReadState.Unread }));
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Completed));
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1), clock: clock,
            readStateReader: receipts, reminderStore: store);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "older", ticks - 5, Recovered: true));
        await monitor.ReconcileAsync();
        Assert.Equal("saved", Assert.Single(monitor.Sessions).TurnId);

        var shown = new List<string>();
        monitor.SessionsChanged += sessions => shown.AddRange(sessions.Select(s => s.TurnId));
        reader.CompletedAt = clock.GetUtcNow().AddTicks(-1);
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "newer", ticks - 1, Recovered: true));
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        Assert.Empty(store.Load());
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "saved", ticks - 6, Recovered: true));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "newer", ticks - 2, Recovered: true));
        await monitor.ReconcileAsync();
        Assert.Empty(shown);
    }

    [Fact]
    public async Task SilentProgressStillOrdersLateEndsAndPublishesQuestionAndTurnChanges()
    {
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source);
        await monitor.StartAsync();
        var changes = new List<(string Turn, CodexTurnStatus Status)>();
        monitor.SessionsChanged += sessions =>
        {
            var session = Assert.Single(sessions);
            changes.Add((session.TurnId, session.Status));
        };
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", 10));
        source.Publish(new(CodexActivitySignalKind.ToolCompleted, "s", "one", 30));
        source.Publish(new(CodexActivitySignalKind.SessionEnded, "s", null, 20));
        Assert.Single(changes);
        source.Publish(new(CodexActivitySignalKind.ToolCompleted, "s", "one", 40) { QuestionsPending = true });
        source.Publish(new(CodexActivitySignalKind.ToolCompleted, "s", "one", 50) { QuestionsPending = false });
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "two", 60));
        Assert.Equal([("one", CodexTurnStatus.Running), ("one", CodexTurnStatus.WaitingForAnswer),
            ("one", CodexTurnStatus.Running), ("two", CodexTurnStatus.Running)], changes);
    }

    [Theory]
    [InlineData(CodexTurnStatus.Completed, CodexTurnStatus.Failed)]
    [InlineData(CodexTurnStatus.Failed, CodexTurnStatus.Completed)]
    public async Task BridgeReceiptsClearOnlyTheExactResultOnce(CodexTurnStatus outcome, CodexTurnStatus other)
    {
        var bridge = ActivityBridgeSnapshot.Empty;
        var store = new MemoryReminders();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(outcome));
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1),
            reminderStore: store, readBridge: () => bridge);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", 10));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "another", "one", 20));
        await monitor.ReconcileAsync();

        var updates = 0;
        monitor.SessionsChanged += _ => updates++;
        bridge = BridgeReceipt("s", "other-turn", outcome);
        monitor.RefreshBridge();
        bridge = BridgeReceipt("s", "one", other);
        monitor.RefreshBridge();
        bridge = ActivityBridgeSnapshot.Empty;
        monitor.RefreshBridge();
        Assert.Equal(2, monitor.Sessions.Count);
        Assert.Equal(0, updates);

        bridge = BridgeReceipt("s", "one", outcome);
        monitor.RefreshBridge();
        bridge = BridgeReceipt("s", "one", outcome);
        monitor.RefreshBridge();
        bridge = ActivityBridgeSnapshot.Empty;
        monitor.RefreshBridge();
        await monitor.ReconcileAsync();
        Assert.Equal(1, updates);
        Assert.Equal("another", Assert.Single(monitor.Sessions).SessionId);
        Assert.Equal("another", Assert.Single(store.Load()).SessionId);
    }

    [Fact]
    public async Task EarlyBridgeReceiptWaitsForConfirmationAndPreventsAResultFlash()
    {
        var bridge = ActivityBridgeSnapshot.Empty;
        var completion = new TaskCompletionSource<CodexTurnStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new FakeCompletionReader((_, _, _) => completion.Task);
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1), readBridge: () => bridge);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", 10));
        var check = monitor.ReconcileAsync();
        var shown = new List<CodexTurnStatus>();
        monitor.SessionsChanged += sessions => shown.AddRange(sessions.Select(s => s.Status));
        bridge = BridgeReceipt("s", "one", CodexTurnStatus.Completed);
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.Running, Assert.Single(monitor.Sessions).Status);
        completion.SetResult(CodexTurnStatus.Completed);
        await check;
        Assert.Empty(monitor.Sessions);
        Assert.Empty(shown);
        Assert.Single(source.Confirmed);
    }

    [Fact]
    public async Task LateBridgeReceiptCannotClearANewerTurnOrItsResult()
    {
        var bridge = ActivityBridgeSnapshot.Empty;
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Completed));
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1), readBridge: () => bridge);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "old", 10));
        await monitor.ReconcileAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "new", 20));
        bridge = BridgeReceipt("s", "old", CodexTurnStatus.Completed);
        monitor.RefreshBridge();
        Assert.Equal(new CodexSessionActivity("s", "new", CodexTurnStatus.Running), Assert.Single(monitor.Sessions));
        await monitor.ReconcileAsync();
        bridge = BridgeReceipt("s", "old", CodexTurnStatus.Completed);
        monitor.RefreshBridge();
        Assert.Equal(new CodexSessionActivity("s", "new", CodexTurnStatus.Completed), Assert.Single(monitor.Sessions));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartChecksBridgeReceiptsBeforeShowingSavedResultsOrStaleWaits(bool hasStaleWait)
    {
        var store = new MemoryReminders();
        store.Save([new("s", "one", CodexTurnStatus.Failed, 10), new("other", "two", CodexTurnStatus.Completed, 20)]);
        var bridge = BridgeReceipt("s", "one", CodexTurnStatus.Failed) with
        {
            Interactions = hasStaleWait ? BridgeQuestion().Interactions : []
        };
        var receipts = new FakeReadStateReader((_, _) => Task.FromResult<IReadOnlyDictionary<string, CodexReadState>>(
            new Dictionary<string, CodexReadState> { ["s"] = CodexReadState.Unread }));
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Unknown));
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1),
            readStateReader: receipts, reminderStore: store, readBridge: () => bridge);
        var active = new List<bool>();
        var displayed = new List<string>();
        monitor.ActivityChanged += active.Add;
        monitor.SessionsChanged += sessions => displayed.AddRange(sessions.Select(s => s.SessionId));
        await monitor.StartAsync();
        await monitor.ReconcileAsync();
        Assert.Empty(active);
        Assert.Equal(["other"], displayed);
        Assert.Equal("other", Assert.Single(store.Load()).SessionId);
    }

    [Fact]
    public async Task LocalQuestionsSurviveToolProgressAndChecksWhileApprovalTakesPriority()
    {
        var status = CodexTurnStatus.Running;
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(status));
        var bridge = ActivityBridgeSnapshot.Empty;
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1), readBridge: () => bridge);
        await monitor.StartAsync();
        CodexTurnStatus Visible() => Assert.Single(monitor.Sessions).Status;
        var question = new CodexActivitySignal(CodexActivitySignalKind.TurnStarted, "s", "one", 10)
            { QuestionsPending = true };
        source.Publish(question);
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Visible());
        source.Publish(new(CodexActivitySignalKind.ToolCompleted, "s", "one", 11));
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Visible());
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "s", "one", 12));
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Visible());
        source.Publish(new(CodexActivitySignalKind.ToolBatchCompleted, "s", "one", 13));
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Visible());
        bridge = BridgeQuestion(approval: true);
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Visible());
        source.Publish(question with { TimestampTicks = 14, QuestionsPending = false });
        bridge = BridgeQuestion();
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Visible());
        bridge = ActivityBridgeSnapshot.Empty;
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.Running, Visible());
        source.Publish(question with { TimestampTicks = 15 });
        status = CodexTurnStatus.Completed;
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.Completed, Visible());
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "two", 16));
        source.Publish(question with { TimestampTicks = 17 });
        Assert.Equal(CodexTurnStatus.Running, Visible());
    }

    [Fact]
    public async Task RestoredQuestionMergesWithHookStartAndStopsOnInterrupt()
    {
        var events = new TaskCompletionSource<IReadOnlyList<CodexActivitySignal>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, readLocalEvents: (_, token) => events.Task.WaitAsync(token));
        monitor.SessionsChanged += sessions =>
        {
            if (sessions.SingleOrDefault()?.Status == CodexTurnStatus.WaitingForAnswer)
            {
                observed.TrySetResult();
            }
        };
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", 10, true));
        events.SetResult([new(CodexActivitySignalKind.TurnStarted, "s", "one", 20, true) { QuestionsPending = true }]);
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(monitor.IsUncertain);
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "one", 30));
        Assert.Empty(monitor.Sessions);
    }

    [Fact]
    public async Task BridgeApprovalTakesPriorityThenRevealsTheQuestionAndRunningTurn()
    {
        var bridge = ActivityBridgeSnapshot.Empty;
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, readBridge: () => bridge);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", 10));
        bridge = BridgeQuestion(approval: true);
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
        bridge = BridgeQuestion();
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Assert.Single(monitor.Sessions).Status);

        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "s", "one", 20));
        bridge = BridgeQuestion(settledAt: 19);
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
        bridge = ActivityBridgeSnapshot.Empty;
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
        bridge = BridgeQuestion(settledAt: 21);
        monitor.RefreshBridge();
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "s", "one", 20));
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Assert.Single(monitor.Sessions).Status);
        bridge = ActivityBridgeSnapshot.Empty;
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.Running, Assert.Single(monitor.Sessions).Status);
    }

    [Fact]
    public async Task BridgeWaitCannotOverrideAStoppedTurnOrResurrectAClearedResult()
    {
        var bridge = BridgeQuestion();
        var status = CodexTurnStatus.Unknown;
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(status));
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1), readBridge: () => bridge);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", 10));
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Assert.Single(monitor.Sessions).Status);
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "one", 20));
        bridge = BridgeQuestion(approval: true);
        monitor.RefreshBridge();
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        Assert.False(monitor.IsActive);

        status = CodexTurnStatus.Failed;
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.Failed, Assert.Single(monitor.Sessions).Status);
        bridge = ActivityBridgeSnapshot.Empty;
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.Failed, Assert.Single(monitor.Sessions).Status);
        bridge = BridgeReceipt("s", "one", status) with { Interactions = BridgeQuestion().Interactions };
        monitor.RefreshBridge();
        Assert.Empty(monitor.Sessions);
        Assert.False(monitor.IsActive);
    }

    [Theory]
    [InlineData(CodexActivitySignalKind.TurnStopped, false)]
    [InlineData(CodexActivitySignalKind.TurnStopped, true)]
    [InlineData(CodexActivitySignalKind.SessionEnded, false)]
    public async Task BridgeOnlyWaitPublishesItsEndEvenWhenTheStartHookWasMissed(
        CodexActivitySignalKind end, bool recovered)
    {
        var bridge = ActivityBridgeSnapshot.Empty;
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, readBridge: () => bridge);
        var active = new List<bool>();
        var counts = new List<int>();
        monitor.ActivityChanged += active.Add;
        monitor.SessionsChanged += sessions => counts.Add(sessions.Count);
        await monitor.StartAsync();
        bridge = BridgeQuestion();
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Assert.Single(monitor.Sessions).Status);
        Assert.False(monitor.IsUncertain);
        source.Publish(new(end, "s", end == CodexActivitySignalKind.SessionEnded ? null : "one", 20, recovered));
        Assert.Equal([1, 0], counts);
        bridge = BridgeQuestion();
        monitor.RefreshBridge();
        Assert.Empty(monitor.Sessions);
        Assert.Equal([true, false], active);
        Assert.Equal([1, 0], counts);
    }

    [Fact]
    public async Task BridgeQuestionKeepsABackedOffTurnActiveUntilDisconnect()
    {
        var bridge = ActivityBridgeSnapshot.Empty;
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.NotLoaded));
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1), readBridge: () => bridge);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", 10));
        for (var i = 0; i < 3; i++)
        {
            await monitor.ReconcileAsync();
        }
        Assert.Empty(monitor.Sessions);
        bridge = BridgeQuestion();
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Assert.Single(monitor.Sessions).Status);
        Assert.True(monitor.IsActive);
        Assert.False(monitor.IsUncertain);
        bridge = ActivityBridgeSnapshot.Empty;
        monitor.RefreshBridge();
        Assert.Empty(monitor.Sessions);
        Assert.False(monitor.IsActive);
    }

    private static BridgeInteraction Side(string turn = "side", bool question = false, bool action = false, long at = 0) =>
        new("child", turn, Approval: false, Question: question, SideChat: true, ActionRequired: action, SampleTicks: at);

    private static ActivityBridgeSnapshot WithSide(params BridgeInteraction[] items) => new(items, (_, _, _) => false);

    [Fact]
    public async Task SideChatHeartbeatTakesOverAnUnloadedHookUntilWithdrawalEvenAfterStop()
    {
        var bridge = ActivityBridgeSnapshot.Empty;
        await using var source = new FakeSignalSource();
        var calls = 0;
        var reader = new FakeCompletionReader((_, _, _) =>
        {
            calls++;
            return Task.FromResult(CodexTurnStatus.NotLoaded);
        });
        var saved = new MemoryReminders();
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1),
            readBridge: () => bridge, reminderStore: saved);
        await monitor.StartAsync();
        var start = new CodexActivitySignal(CodexActivitySignalKind.TurnStarted, "child", "side", 10);
        source.Publish(start);
        await monitor.ReconcileAsync();
        Assert.True(monitor.IsUncertain);
        await monitor.ReconcileAsync();
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        bridge = WithSide(Side());
        monitor.RefreshBridge();
        var live = new CodexSessionActivity("child", "side", CodexTurnStatus.Running, SideChat: true);
        Assert.Equal(live, Assert.Single(monitor.Sessions));
        var before = calls;
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "child", "side", 20));
        await monitor.ReconcileAsync();
        Assert.Equal(live, Assert.Single(monitor.Sessions));
        Assert.Equal(before, calls);
        bridge = ActivityBridgeSnapshot.Empty;
        monitor.RefreshBridge();
        Assert.Empty(monitor.Sessions);
        source.Publish(start with { Recovered = true });
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "child", "side", 21));
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        Assert.Empty(saved.Load());
        Assert.Equal(before, calls);
    }

    [Fact]
    public async Task SideChatBeforeAnyHookShowsOnlyCurrentRequestsAndRetiresItsExactReplay()
    {
        var bridge = WithSide(Side(at: 10));
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source, readBridge: () => bridge);
        var changes = new List<bool>();
        monitor.ActivityChanged += changes.Add;
        await monitor.StartAsync();
        var start = new CodexActivitySignal(CodexActivitySignalKind.TurnStarted, "child", "side", 5, true);
        source.Publish(start);
        Assert.Equal(CodexTurnStatus.Running, Assert.Single(monitor.Sessions).Status);
        bridge = WithSide(Side(action: true, at: 12));
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.WaitingForAction, Assert.Single(monitor.Sessions).Status);
        Assert.False(monitor.IsUncertain);
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "child", "side", 11));
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
        bridge = WithSide(Side(question: true, action: true, at: 15));
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
        bridge = WithSide(Side(question: true, at: 18));
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Assert.Single(monitor.Sessions).Status);
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "child", "side", 16));
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Assert.Single(monitor.Sessions).Status);
        bridge = WithSide(Side(at: 20));
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.Running, Assert.Single(monitor.Sessions).Status);
        bridge = ActivityBridgeSnapshot.Empty;
        monitor.RefreshBridge();
        Assert.Equal(start, Assert.Single(source.Confirmed));
        Assert.Empty(monitor.Sessions);
        Assert.Equal([true, false], changes);
        bridge = WithSide(Side(at: 30));
        monitor.RefreshBridge();
        Assert.True(Assert.Single(monitor.Sessions).SideChat);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SideChatCanIdentifyAnApprovalOnEitherSideOfAnEarlyStop(bool permissionFirst)
    {
        var bridge = ActivityBridgeSnapshot.Empty;
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.NotLoaded));
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1),
            readBridge: () => bridge);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "child", "side", 5));
        var prompt = new CodexActivitySignal(CodexActivitySignalKind.PermissionRequested, "child", "side",
            permissionFirst ? 10 : 12);
        if (permissionFirst) source.Publish(prompt);
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "child", "side", 11));
        if (!permissionFirst) source.Publish(prompt);
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        bridge = WithSide(Side(action: true, at: 15));
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
        // A sampled settlement can be the only evidence between two prompts.
        bridge = WithSide(Side(action: true, at: 20) with { ApprovalSettledTicks = 16 });
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.WaitingForAction, Assert.Single(monitor.Sessions).Status);
        source.Publish(prompt with { TimestampTicks = 18 });
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task SideChatSupersedesAnOlderUnverifiedHookButNotANewerStart(int misses)
    {
        var bridge = ActivityBridgeSnapshot.Empty;
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.NotLoaded));
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1),
            readBridge: () => bridge);
        await monitor.StartAsync();
        var start = new CodexActivitySignal(CodexActivitySignalKind.TurnStarted, "child", "older", 10);
        source.Publish(start);
        for (var i = 0; i < misses; i++) await monitor.ReconcileAsync();
        bridge = WithSide(Side(question: true, at: 20));
        monitor.RefreshBridge();
        var current = new CodexSessionActivity("child", "side", CodexTurnStatus.WaitingForAnswer, SideChat: true);
        Assert.Equal(current, Assert.Single(monitor.Sessions));
        source.Publish(start with { TurnId = "delayed", TimestampTicks = 15 });
        Assert.Equal(current, Assert.Single(monitor.Sessions));
        source.Publish(start with { TurnId = "newer", TimestampTicks = 25 });
        bridge = WithSide(Side(at: 30));
        monitor.RefreshBridge();
        Assert.Equal("newer", Assert.Single(monitor.Sessions).TurnId);
        bridge = WithSide(Side(turn: "newer", at: 35));
        monitor.RefreshBridge();
        Assert.True(Assert.Single(monitor.Sessions).SideChat);
        bridge = ActivityBridgeSnapshot.Empty;
        monitor.RefreshBridge();
        Assert.Empty(monitor.Sessions);
        Assert.Equal("newer", Assert.Single(source.Confirmed).TurnId);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SideChatWithdrawalDiscardsInFlightHookChecks(bool startFirst, bool stop)
    {
        var bridge = ActivityBridgeSnapshot.Empty;
        await using var source = new FakeSignalSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<CodexTurnStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new FakeCompletionReader((_, _, ct) =>
        {
            entered.TrySetResult();
            return reply.Task.WaitAsync(ct);
        }, DateTimeOffset.UtcNow.AddSeconds(3));
        var saved = new MemoryReminders();
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1),
            readBridge: () => bridge, reminderStore: saved);
        await monitor.StartAsync();
        var ticks = DateTimeOffset.UtcNow.UtcTicks;
        if (startFirst) source.Publish(new(CodexActivitySignalKind.TurnStarted, "child", "side", ticks));
        if (stop) source.Publish(new(CodexActivitySignalKind.TurnStopped, "child", "side", ticks + 1));
        var checking = monitor.ReconcileAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        bridge = WithSide(Side(at: ticks + 2));
        monitor.RefreshBridge();
        Assert.True(Assert.Single(monitor.Sessions).SideChat);
        bridge = ActivityBridgeSnapshot.Empty;
        monitor.RefreshBridge();
        reply.SetResult(CodexTurnStatus.Completed);
        await checking;
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        Assert.Empty(saved.Load());
    }

    [Fact]
    public async Task SideChatCanConfirmAPermissionAfterAStopWithoutAStart()
    {
        var bridge = ActivityBridgeSnapshot.Empty;
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.NotLoaded));
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1),
            readBridge: () => bridge);
        await monitor.StartAsync();
        var now = DateTimeOffset.UtcNow.UtcTicks;
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "child", "side", now));
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "child", "side", now + 1));
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        bridge = WithSide(Side(action: true, at: now + 2));
        monitor.RefreshBridge();
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
    }

    [Fact]
    public async Task SideChatHeartbeatCannotConvertAPersistentTurnOrReviveItsReadResult()
    {
        var bridge = ActivityBridgeSnapshot.Empty;
        await using var source = new FakeSignalSource();
        var status = CodexTurnStatus.Running;
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(status));
        var saved = new MemoryReminders();
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1),
            readBridge: () => bridge, reminderStore: saved);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "child", "side", 10));
        await monitor.ReconcileAsync();
        bridge = WithSide(Side(action: true, at: 15), Side(turn: "sibling") with { SessionId = "independent" });
        monitor.RefreshBridge();
        Assert.False(monitor.Sessions.Single(s => s.SessionId == "child").SideChat);
        status = CodexTurnStatus.Completed;
        await monitor.ReconcileAsync();
        Assert.Equal("child", Assert.Single(saved.Load()).SessionId);
        bridge = bridge with { WasRead = (s, t, _) => s == "child" && t == "side" };
        monitor.RefreshBridge();
        bridge = WithSide(Side(at: 20), Side(turn: "sibling") with { SessionId = "independent" });
        monitor.RefreshBridge();
        Assert.Equal("independent", Assert.Single(monitor.Sessions).SessionId);
        await monitor.ReconcileAsync();
        Assert.Empty(saved.Load());
    }

    private static ActivityBridgeSnapshot BridgeQuestion(bool approval = false, long settledAt = 0) =>
        new([new("s", "one", approval, Question: true, ApprovalSettledTicks: settledAt)], (_, _, _) => false);

    private static ActivityBridgeSnapshot BridgeReceipt(string session, string turn, CodexTurnStatus outcome) =>
        new([], (s, t, status) => s == session && t == turn && status == outcome);

    [Fact]
    public async Task AnUnrelatedToolCannotClearTheOnlyApproval()
    {
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "t", 10));
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "s", "t", 20));
        source.Publish(new(CodexActivitySignalKind.ToolCompleted, "s", "t", 21));
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
    }

    [Fact]
    public async Task OnlyTheSameTurnsNewerBatchBoundaryClearsAllParallelApprovals()
    {
        await using var source = new FakeSignalSource();
        var status = CodexTurnStatus.Running;
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(status));
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1));
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", 10));
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "s", "one", 20));
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "s", "one", 20));
        source.Publish(new(CodexActivitySignalKind.ToolCompleted, "s", "one", 15));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "one", 22));
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
        Assert.True(monitor.IsActive);
        Assert.False(monitor.IsUncertain);
        status = CodexTurnStatus.NotLoaded;
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "s", "one", 25));
        source.Publish(new(CodexActivitySignalKind.ToolCompleted, "s", "one", 30));
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
        // Two completed tools can share the same millisecond in a rollout.
        source.Publish(new(CodexActivitySignalKind.ToolCompleted, "s", "one", 30));
        source.Publish(new(CodexActivitySignalKind.ToolBatchCompleted, "s", "other", 32));
        source.Publish(new(CodexActivitySignalKind.ToolBatchCompleted, "unrelated", "one", 33));
        source.Publish(new(CodexActivitySignalKind.ToolBatchCompleted, "s", "one", 23));
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
        source.Publish(new(CodexActivitySignalKind.ToolBatchCompleted, "s", "one", 31));
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "s", "one", 25));
        Assert.Equal(CodexTurnStatus.Running, Assert.Single(monitor.Sessions).Status);
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "s", "one", 35));
        source.Publish(new(CodexActivitySignalKind.ToolBatchCompleted, "s", "one", 31));
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(monitor.Sessions).Status);
        status = CodexTurnStatus.Completed;
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.Completed, Assert.Single(monitor.Sessions).Status);
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "s", "one", 40));
        Assert.Equal(CodexTurnStatus.Completed, Assert.Single(monitor.Sessions).Status);
    }

    [Fact]
    public async Task ApprovalCanRecoverAMissingStartAndInterruptClearsOnlyThatThread()
    {
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "a", "one", 30));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "a", "one", 10));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "b", "two", 20));
        Assert.Equal([CodexTurnStatus.WaitingForApproval, CodexTurnStatus.Running],
            monitor.Sessions.Select(t => t.Status));
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "a", "one", 40));
        source.Publish(new(CodexActivitySignalKind.PermissionRequested, "a", "one", 32));
        Assert.Equal("b", Assert.Single(monitor.Sessions).SessionId);
    }

    [Fact]
    public async Task AnOldAlertOrPendingCheckCannotRemoveANewerTurn()
    {
        var clock = new ManualClock();
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, turn, _) =>
            Task.FromResult(turn == "old" ? CodexTurnStatus.Completed : CodexTurnStatus.Unknown));
        await using var monitor = new CodexActivityMonitor(source, reader, clock: clock);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "old"));
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.Completed, Assert.Single(monitor.Sessions).Status);
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "new"));
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "old"));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal("new", Assert.Single(monitor.Sessions).TurnId);
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "s", "new"));
        await monitor.ReconcileAsync();
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Empty(monitor.Sessions);
        Assert.Single(source.Confirmed);
    }

    [Fact]
    public async Task UnloadedHookOnlyTurnBacksOffWithoutInventingAnOutcomeAndCanRecover()
    {
        var clock = new ManualClock();
        await using var source = new FakeSignalSource();
        var status = CodexTurnStatus.NotLoaded;
        var calls = 0;
        var reader = new FakeCompletionReader((_, _, _) => { calls++; return Task.FromResult(status); });
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromHours(1), clock: clock);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "s", "turn"));
        await monitor.ReconcileAsync();
        Assert.True(monitor.IsUncertain);
        await monitor.ReconcileAsync();
        await monitor.ReconcileAsync();
        Assert.Empty(monitor.Sessions);
        await monitor.ReconcileAsync();
        Assert.Equal(3, calls);
        Assert.Empty(source.Confirmed);
        status = CodexTurnStatus.Running;
        clock.Advance(TimeSpan.FromMinutes(1));
        await monitor.ReconcileAsync();
        Assert.Equal(CodexTurnStatus.Running, Assert.Single(monitor.Sessions).Status);
    }

    [Fact]
    public async Task LocalProgressRepairsAMissingHookAndPreservesTheBridgesTimestamp()
    {
        await using var source = new FakeSignalSource();
        var events = new TaskCompletionSource<IReadOnlyList<CodexActivitySignal>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var status = CodexTurnStatus.Unknown;
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(status));
        await using var monitor = new CodexActivityMonitor(source, reader,
            readLocalEvents: (_, token) => events.Task.WaitAsync(token));
        monitor.SessionsChanged += sessions =>
        {
            if (sessions.Count == 2 && sessions.All(t => t.Status == CodexTurnStatus.Running))
            {
                observed.TrySetResult();
            }
        };
        await monitor.StartAsync();
        var start = new CodexActivitySignal(CodexActivitySignalKind.TurnStarted, "a", "1", 123, true);
        source.Publish(start);
        events.SetResult([new(CodexActivitySignalKind.TurnStarted, "a", "1", 456),
            new(CodexActivitySignalKind.TurnStarted, "b", "2", 789)]);
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        status = CodexTurnStatus.NotLoaded;
        for (var i = 0; i < 4; i++)
        {
            await monitor.ReconcileAsync();
        }
        Assert.Equal(2, monitor.Sessions.Count);
        status = CodexTurnStatus.Completed;
        await monitor.ReconcileAsync();
        Assert.Equal(start, Assert.Single(source.Confirmed));
        Assert.All(monitor.Sessions, item => Assert.Equal(CodexTurnStatus.Completed, item.Status));
    }

    [Theory]
    [InlineData(CodexActivitySignalKind.TurnStopped)]
    [InlineData(CodexActivitySignalKind.SessionEnded)]
    public async Task EarlierLogStartCannotReviveATurnAlreadyClosedByTheBridge(CodexActivitySignalKind end)
    {
        await using var source = new FakeSignalSource();
        var events = new TaskCompletionSource<IReadOnlyList<CodexActivitySignal>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var monitor = new CodexActivityMonitor(source, readLocalEvents: (_, token) => events.Task.WaitAsync(token));
        var shown = new List<string>();
        monitor.SessionsChanged += sessions =>
        {
            shown.AddRange(sessions.Select(s => s.TurnId));
            if (sessions.Any(s => s.TurnId == "next"))
            {
                observed.TrySetResult();
            }
        };
        await monitor.StartAsync();
        source.Publish(new(end, "a", end == CodexActivitySignalKind.SessionEnded ? null : "old", 200));
        events.SetResult([new(CodexActivitySignalKind.TurnStarted, "a", "old", 100),
            new(CodexActivitySignalKind.TurnStarted, "a", "next", 300)]);
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(["next"], shown);
    }

    [Fact]
    public async Task OlderTimeoutCannotOverrideNewProgressInTheSameTurn()
    {
        await using var source = new FakeSignalSource();
        var events = new TaskCompletionSource<IReadOnlyList<CodexActivitySignal>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var query = new TaskCompletionSource<CodexTurnStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new FakeCompletionReader((_, _, _) => query.Task);
        await using var monitor = new CodexActivityMonitor(source, reader,
            readLocalEvents: (_, token) => events.Task.WaitAsync(token));
        monitor.SessionsChanged += sessions =>
        {
            if (sessions.Count == 2)
            {
                observed.TrySetResult();
            }
        };
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "a", "turn", 10));
        var check = monitor.ReconcileAsync();
        events.SetResult([new(CodexActivitySignalKind.TurnStarted, "a", "turn", 20),
            new(CodexActivitySignalKind.TurnStarted, "b", "other", 21)]);
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        query.SetException(new TimeoutException());
        await check;
        Assert.All(monitor.Sessions, s => Assert.Equal(CodexTurnStatus.Running, s.Status));
    }

    private sealed class ManualClock : TimeProvider, ITimer
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        private DateTimeOffset? _next;
        private TimerCallback? _callback;
        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            Change(dueTime, period);
            return this;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _next = dueTime == Timeout.InfiniteTimeSpan ? null : _now + dueTime;
            return true;
        }

        public void Advance(TimeSpan delta)
        {
            _now += delta;
            if (_now >= _next)
            {
                _callback!(null);
            }
        }

        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task FailedCheckForOldTurnCannotMarkNewTurnUncertain()
    {
        await using var source = new FakeSignalSource();
        var result = new TaskCompletionSource<CodexTurnStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new FakeCompletionReader((_, _, _) => result.Task);
        await using var monitor = new CodexActivityMonitor(source, reader);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "old"));
        var reconciliation = monitor.ReconcileAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "new"));
        result.SetException(new InvalidOperationException("old check failed"));
        await reconciliation;
        Assert.True(monitor.IsActive);
        Assert.False(monitor.IsUncertain);
    }

    [Fact]
    public async Task OneUncertainSessionDoesNotHideAnotherConfirmedRunningTurn()
    {
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromException<CodexTurnStatus>(new InvalidOperationException("unavailable")));
        await using var monitor = new CodexActivityMonitor(source, reader);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "old-session", "old"));
        await monitor.ReconcileAsync();
        Assert.True(monitor.IsUncertain);
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "new-session", "new"));
        Assert.True(monitor.IsActive);
        Assert.False(monitor.IsUncertain);
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "new-session", "new"));
        Assert.True(monitor.IsUncertain);
    }

    [Fact]
    public async Task FailedLocalReadDuringShutdownDoesNotLeakEitherClient()
    {
        var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Unknown));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new IOException("local read failed");
        var monitor = new CodexActivityMonitor(source, reader, readLocalEvents: async (_, token) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { throw failure; }
            return [];
        });
        await monitor.StartAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => monitor.DisposeAsync().AsTask()));
        await monitor.DisposeAsync();
        Assert.True(source.IsDisposed);
        Assert.True(reader.IsDisposed);
    }

    [Fact]
    public async Task DisposalDuringTimerTickStillDisposesSignalSource()
    {
        var source = new FakeSignalSource();
        var checkedTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new FakeCompletionReader((_, _, _) =>
        {
            checkedTurn.TrySetResult();
            return Task.FromResult(CodexTurnStatus.Unknown);
        });
        var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromMilliseconds(1));
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "turn"));
        await checkedTurn.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Hold unsubscription open so timer ticks overlap shutdown before source cleanup.
        source.OnUnsubscribe = () => Task.Delay(200).GetAwaiter().GetResult();
        await monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(source.IsDisposed);
    }

    [Fact]
    public async Task CompletionOfOneSessionDoesNotHideAnotherUnconfirmedSession()
    {
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((session, _, _) => Task.FromResult(session == "finished" ? CodexTurnStatus.Completed : CodexTurnStatus.Unknown));
        await using var monitor = new CodexActivityMonitor(source, reader);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "finished", "turn-a"));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "running", "turn-b"));

        await monitor.ReconcileAsync();
        await monitor.ReconcileAsync();
        Assert.True(monitor.IsActive);
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "running", "turn-b"));
        Assert.False(monitor.IsActive);
    }

    [Fact]
    public async Task LateCompletionCheckCannotClearANewerTurn()
    {
        await using var source = new FakeSignalSource();
        var result = new TaskCompletionSource<CodexTurnStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new FakeCompletionReader((_, _, _) => result.Task);
        await using var monitor = new CodexActivityMonitor(source, reader);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "old"));
        var reconciliation = monitor.ReconcileAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "new"));
        result.SetResult(CodexTurnStatus.Completed);

        await reconciliation;
        Assert.True(monitor.IsActive);
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "session", "new"));
        Assert.False(monitor.IsActive);
    }

    [Fact]
    public async Task TimedOutCheckKeepsActivityAndRetriesLater()
    {
        await using var source = new FakeSignalSource();
        var attempts = 0;
        var reader = new FakeCompletionReader(async (_, _, token) =>
        {
            if (++attempts == 1)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return CodexTurnStatus.Completed;
        });
        await using var monitor = new CodexActivityMonitor(source, reader,
            requestTimeout: TimeSpan.FromMilliseconds(30));
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "turn"));

        await monitor.ReconcileAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(monitor.IsActive);
        await monitor.ReconcileAsync();
        Assert.False(monitor.IsActive);
    }

    [Fact]
    public async Task DisposalCancelsPendingCheckWithoutClearingActivity()
    {
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader(async (_, _, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return CodexTurnStatus.Completed;
        });
        await using var monitor = new CodexActivityMonitor(source, reader);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "turn"));
        var reconciliation = monitor.ReconcileAsync();

        await monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reconciliation);
        Assert.True(monitor.IsActive);
    }

    [Fact]
    public async Task IdleMonitorDoesNotQueryCompletion()
    {
        await using var source = new FakeSignalSource();
        var reads = 0;
        var reader = new FakeCompletionReader((_, _, _) =>
        {
            reads++;
            return Task.FromResult(CodexTurnStatus.Unknown);
        });
        await using var monitor = new CodexActivityMonitor(source, reader);
        await monitor.StartAsync();
        await monitor.ReconcileAsync();
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task PeriodicCheckRecoversMissingStopWithoutAnotherHook()
    {
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Completed));
        await using var monitor = new CodexActivityMonitor(source, reader, TimeSpan.FromMilliseconds(20));
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.ActivityChanged += active =>
        {
            if (!active)
            {
                stopped.TrySetResult();
            }
        };
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "turn"));

        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(monitor.IsActive);
    }

    [Fact]
    public async Task FailedCompletionCheckPreservesActivityAndCanRecoverOnRetry()
    {
        await using var source = new FakeSignalSource();
        var attempts = 0;
        var reader = new FakeCompletionReader((_, _, _) => ++attempts == 1
            ? Task.FromException<CodexTurnStatus>(new InvalidOperationException("Unavailable"))
            : Task.FromResult(CodexTurnStatus.Completed));
        await using var monitor = new CodexActivityMonitor(source, reader);
        await monitor.StartAsync();
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "turn"));

        await monitor.ReconcileAsync();
        Assert.True(monitor.IsActive);
        Assert.True(monitor.IsUncertain);
        await monitor.ReconcileAsync();
        Assert.False(monitor.IsActive);
        Assert.False(monitor.IsUncertain);
    }

    [Fact]
    public async Task ConfirmedCompletionRecoversMissingStopAfterAnotherSessionFinishes()
    {
        await using var source = new FakeSignalSource();
        var reader = new FakeCompletionReader((_, _, _) => Task.FromResult(CodexTurnStatus.Completed));
        await using var monitor = new CodexActivityMonitor(source, reader);
        var changes = new List<bool>();
        monitor.ActivityChanged += changes.Add;
        await monitor.StartAsync();

        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session-a", "turn-a"));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session-b", "turn-b"));
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "session-b", "turn-b"));
        Assert.True(monitor.IsActive);

        await monitor.ReconcileAsync();

        Assert.False(monitor.IsActive);
        Assert.Equal([true, false], changes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task MissingStopLeavesActivityActiveAfterAnotherSessionFinishes(
        bool deliverFirstStop,
        bool expectedActivity)
    {
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source);
        var changes = new List<bool>();
        monitor.ActivityChanged += changes.Add;
        await monitor.StartAsync();

        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session-a", "turn-a"));

        // Session A has finished externally. Simulate either delivery or loss of its Stop.
        // No SessionEnd is delivered, as the Codex session can remain open between turns.
        if (deliverFirstStop)
        {
            source.Publish(new(CodexActivitySignalKind.TurnStopped, "session-a", "turn-a"));
        }

        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session-b", "turn-b"));
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "session-b", "turn-b"));
        source.Publish(new(CodexActivitySignalKind.SessionEnded, "session-b"));

        // Characterizes the current limitation, rather than asserting recovery exists.
        Assert.Equal(expectedActivity, monitor.IsActive);
        if (deliverFirstStop)
        {
            Assert.Equal([true, false, true, false], changes);
        }
        else
        {
            Assert.Equal([true], changes);
        }

        // A final event for the stranded session clears the activity immediately.
        source.Publish(new(CodexActivitySignalKind.SessionEnded, "session-a"));
        Assert.False(monitor.IsActive);
        Assert.False(changes[^1]);
    }

    [Fact]
    public async Task FirstStartEnablesActivityAndDuplicateStartIsIdempotent()
    {
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source);
        var changes = new List<bool>();
        monitor.ActivityChanged += changes.Add;
        await monitor.StartAsync();

        var start = new CodexActivitySignal(CodexActivitySignalKind.TurnStarted, "session", "turn");
        source.Publish(start);
        source.Publish(start);

        Assert.True(monitor.IsActive);
        Assert.Equal([true], changes);
    }

    [Fact]
    public async Task ParallelTurnsStayActiveUntilBothStop()
    {
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source);
        var changes = new List<bool>();
        monitor.ActivityChanged += changes.Add;
        await monitor.StartAsync();

        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session-a", "turn-a"));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session-b", "turn-b"));
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "session-a", "turn-a"));

        Assert.True(monitor.IsActive);
        Assert.Equal([true], changes);

        source.Publish(new(CodexActivitySignalKind.TurnStopped, "session-b", "turn-b"));

        Assert.False(monitor.IsActive);
        Assert.Equal([true, false], changes);
    }

    [Fact]
    public async Task UnknownStopIsNoOp()
    {
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source);
        var changes = new List<bool>();
        monitor.ActivityChanged += changes.Add;
        await monitor.StartAsync();

        source.Publish(new(CodexActivitySignalKind.TurnStopped, "unknown", "unknown"));

        Assert.False(monitor.IsActive);
        Assert.Empty(changes);
    }

    [Fact]
    public async Task NewTurnInSameSessionReplacesOrphanedTurn()
    {
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source);
        var changes = new List<bool>();
        string? diagnostic = null;
        monitor.ActivityChanged += changes.Add;
        monitor.DiagnosticMessage += (_, message) =>
        {
            if (message.StartsWith("Recovered stale", StringComparison.Ordinal)) { diagnostic = message; }
        };
        await monitor.StartAsync();

        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "aborted-turn"));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "next-turn"));
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "session", "next-turn"));

        Assert.False(monitor.IsActive);
        Assert.Equal([true, false], changes);
        Assert.Equal("Recovered stale Codex activity state for one session.", diagnostic);
    }

    [Fact]
    public async Task LateStopForReplacedTurnCannotStopCurrentTurn()
    {
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source);
        var changes = new List<bool>();
        monitor.ActivityChanged += changes.Add;
        await monitor.StartAsync();

        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "old-turn"));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "current-turn"));
        source.Publish(new(CodexActivitySignalKind.TurnStopped, "session", "old-turn"));

        Assert.True(monitor.IsActive);
        Assert.Equal([true], changes);

        source.Publish(new(CodexActivitySignalKind.TurnStopped, "session", "current-turn"));

        Assert.False(monitor.IsActive);
        Assert.Equal([true, false], changes);
    }

    [Fact]
    public async Task SessionEndRemovesOnlyTurnsFromThatSession()
    {
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source);
        var changes = new List<bool>();
        monitor.ActivityChanged += changes.Add;
        await monitor.StartAsync();

        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session-a", "turn-a1"));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session-a", "turn-a2"));
        source.Publish(new(CodexActivitySignalKind.TurnStarted, "session-b", "turn-b"));
        source.Publish(new(CodexActivitySignalKind.SessionEnded, "session-a"));

        Assert.True(monitor.IsActive);
        Assert.Equal([true], changes);

        source.Publish(new(CodexActivitySignalKind.SessionEnded, "session-b"));

        Assert.False(monitor.IsActive);
        Assert.Equal([true, false], changes);
    }

    [Fact]
    public async Task ActivityNotificationsAreSerializedWithStateTransitions()
    {
        await using var source = new FakeSignalSource();
        await using var monitor = new CodexActivityMonitor(source);
        var changes = new List<bool>();
        var startNotificationEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var stopNotificationEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStartNotification = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.ActivityChanged += isActive =>
        {
            lock (changes)
            {
                changes.Add(isActive);
            }

            if (isActive)
            {
                startNotificationEntered.TrySetResult();
                releaseStartNotification.Task.GetAwaiter().GetResult();
            }
            else
            {
                stopNotificationEntered.TrySetResult();
            }
        };
        await monitor.StartAsync();

        var startPublish = Task.Run(() =>
            source.Publish(new(CodexActivitySignalKind.TurnStarted, "session", "turn")));
        await startNotificationEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var stopPublish = Task.Run(() =>
            source.Publish(new(CodexActivitySignalKind.TurnStopped, "session", "turn")));

        await Assert.ThrowsAsync<TimeoutException>(() =>
            stopNotificationEntered.Task.WaitAsync(TimeSpan.FromMilliseconds(100)));
        releaseStartNotification.TrySetResult();
        await Task.WhenAll(startPublish, stopPublish).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal([true, false], changes);
        Assert.False(monitor.IsActive);
    }

    private sealed class FakeCompletionReader(
        Func<string, string, CancellationToken, Task<CodexTurnStatus>> read,
        DateTimeOffset? completedAt = null, bool superseded = false) : ICodexTurnCompletionReader, IAsyncDisposable
    {
        internal DateTimeOffset? CompletedAt { get; set; } = completedAt;
        internal bool IsDisposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }

        public async Task<CodexTurnObservation> ReadStatusAsync(
            string sessionId, string turnId, CancellationToken cancellationToken)
        {
            var status = await read(sessionId, turnId, cancellationToken);
            return new(status, CompletedAt) { Superseded = superseded && status == CodexTurnStatus.Unknown };
        }
    }

    private sealed class MemoryReminders : IActivityReminderStore
    {
        private IReadOnlyList<ActivityReminder> _items = [];
        public IReadOnlyList<ActivityReminder> Load() => _items;
        public void Save(IReadOnlyList<ActivityReminder> reminders) => _items = reminders;
    }

    private sealed class FakeReadStateReader(
        Func<IReadOnlyCollection<string>, CancellationToken,
            Task<IReadOnlyDictionary<string, CodexReadState>>> read) : ICodexReadStateReader
    {
        public Task<IReadOnlyDictionary<string, CodexReadState>> ReadAsync(
            IReadOnlyCollection<string> sessionIds, CancellationToken cancellationToken) => read(sessionIds, cancellationToken);
    }

    private sealed class FakeSignalSource : ICodexActivitySignalSource
    {
        private Action<CodexActivitySignal>? _signalReceived;
        public Action? OnUnsubscribe { get; set; }
        public List<CodexActivitySignal> Confirmed { get; } = [];
        public void AcknowledgeCompletion(CodexActivitySignal start) => Confirmed.Add(start);
        public bool IsDisposed { get; private set; }

        public event Action<CodexActivitySignal>? SignalReceived
        {
            add => _signalReceived += value;
            remove
            {
                OnUnsubscribe?.Invoke();
                _signalReceived -= value;
            }
        }

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Publish(CodexActivitySignal signal) => _signalReceived?.Invoke(signal);

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
