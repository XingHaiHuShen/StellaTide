using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Codex.Hooks;

namespace StellaTide.Tests;

public sealed class CodexActivityRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("StellaTide.Tests.Recovery.");
    private readonly CodexActivitySignal _start = new(
        CodexActivitySignalKind.TurnStarted, Guid.NewGuid().ToString("N"), "turn", DateTime.UtcNow.Ticks);

    private string StateFile => Path.Combine(_directory.FullName, _start.SessionId + ".json");

    [Fact]
    public async Task ImpossibleTicksNeverSetThePipeOrderingBoundary()
    {
        var last = _start with { TurnId = "future", TimestampTicks = DateTime.MaxValue.Ticks };
        var received = await DeliverAsync(_start with { TimestampTicks = -1 },
            _start with { TimestampTicks = long.MaxValue },
            _start with { TimestampTicks = DateTime.MaxValue.Ticks + 1 }, _start, last);
        Assert.Equal([_start, last], received);
    }

    [Fact]
    public async Task PermissionSignalDoesNotSuppressDelayedStartOrStopForTheSameTurn()
    {
        var approval = _start with
        {
            Kind = CodexActivitySignalKind.PermissionRequested, TimestampTicks = _start.TimestampTicks + 1
        };
        var stop = _start with { Kind = CodexActivitySignalKind.TurnStopped, TimestampTicks = _start.TimestampTicks + 2 };
        var received = await DeliverAsync(approval, _start, stop, approval);
        Assert.Equal([approval, _start, stop], received);
    }

    [Fact]
    public async Task EarlierTurnStopCannotHideDelayedStartOfNextTurn()
    {
        var next = _start with { TurnId = "next", TimestampTicks = _start.TimestampTicks + 1 };
        var lateStop = _start with { Kind = CodexActivitySignalKind.TurnStopped, TimestampTicks = _start.TimestampTicks + 2 };
        var nextStop = lateStop with { TurnId = "next", TimestampTicks = _start.TimestampTicks + 3 };
        var received = await DeliverAsync(_start, lateStop, next, next, lateStop, nextStop, _start, next);
        Assert.Equal([_start, lateStop, next, nextStop], received);
    }

    [Fact]
    public async Task EarlierTurnStopCannotHideStartRecoveredFromFile()
    {
        var pipeName = $"StellaTide.Tests.{Guid.NewGuid():N}";
        await using var source = new CodexActivityPipeSignalSource(pipeName, stateDirectory: _directory.FullName);
        var stop = _start with { Kind = CodexActivitySignalKind.TurnStopped, TimestampTicks = _start.TimestampTicks + 2 };
        var next = _start with { TurnId = "next", TimestampTicks = _start.TimestampTicks + 1 };
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CodexActivitySignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SignalReceived += signal =>
        {
            if (signal == stop)
            {
                stopped.TrySetResult();
            }
            else
            {
                started.TrySetResult(signal);
            }
        };
        await source.StartAsync();
        Assert.True(await CodexActivityPipeClient.TrySendAsync(stop, pipeName));
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Save(next);
        Assert.Equal(next with { Recovered = true }, await started.Task.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task UnrelatedLateStopCannotSuppressCompletionOfCurrentTurn()
    {
        var next = _start with { TurnId = "next", TimestampTicks = _start.TimestampTicks + 1 };
        var nextStop = next with { Kind = CodexActivitySignalKind.TurnStopped, TimestampTicks = _start.TimestampTicks + 2 };
        var lateStop = nextStop with { TurnId = _start.TurnId, TimestampTicks = _start.TimestampTicks + 3 };
        var received = await DeliverAsync(_start, next, lateStop, nextStop, nextStop, lateStop);
        Assert.Equal([_start, next, lateStop, nextStop], received);
    }

    [Fact]
    public async Task LongSequenceOfStopsCannotResurrectAnEvictedTurn()
    {
        var stops = Enumerable.Range(1, 16).Select(index => _start with
        {
            Kind = CodexActivitySignalKind.TurnStopped,
            TurnId = $"turn-{index}",
            TimestampTicks = _start.TimestampTicks + index
        }).ToArray();
        var received = await DeliverAsync([.. stops, _start with { TurnId = stops[0].TurnId }, stops[0]]);
        Assert.Equal(stops, received);
    }

    [Fact]
    public async Task OutOfOrderStopsAndSessionEndRejectOldStarts()
    {
        var next = _start with { TurnId = "next", TimestampTicks = _start.TimestampTicks + 1 };
        var nextStop = next with { Kind = CodexActivitySignalKind.TurnStopped, TimestampTicks = _start.TimestampTicks + 2 };
        var lateStop = nextStop with { TurnId = _start.TurnId, TimestampTicks = _start.TimestampTicks + 3 };
        var ended = _start with { Kind = CodexActivitySignalKind.SessionEnded, TurnId = null, TimestampTicks = _start.TimestampTicks + 4 };
        var restarted = _start with { TurnId = "restarted", TimestampTicks = _start.TimestampTicks + 5 };
        var received = await DeliverAsync(nextStop, lateStop, _start, next, ended, next, ended, nextStop, restarted, _start, ended);
        Assert.Equal([nextStop, lateStop, ended, restarted], received);
    }

    [Fact]
    public async Task ConfirmedStartIsNotReplayedAsRunningAfterRestart()
    {
        // The PowerShell bridge writes only these four properties.
        File.WriteAllText(StateFile, JsonSerializer.Serialize(new
        {
            _start.Kind,
            _start.SessionId,
            _start.TurnId,
            _start.TimestampTicks
        }));
        await using (var source = CreateSource())
        {
            var start = await ReadFirstSignalAsync(source);
            Assert.Equal(_start with { Recovered = true }, start);
            source.AcknowledgeCompletion(start);
        }

        Assert.DoesNotContain("Recovered", File.ReadAllText(StateFile), StringComparison.Ordinal);
        File.SetLastWriteTimeUtc(StateFile, DateTime.UtcNow.AddSeconds(-2));
        await using var restarted = CreateSource();
        var stopped = await ReadFirstSignalAsync(restarted);
        Assert.Equal(_start with { Kind = CodexActivitySignalKind.TurnStopped, Recovered = true }, stopped);
        var next = _start with { TurnId = "next", TimestampTicks = _start.TimestampTicks + 1 };
        var received = new TaskCompletionSource<CodexActivitySignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        restarted.SignalReceived += signal => received.TrySetResult(signal);
        Save(next);
        Assert.Equal(next with { Recovered = true }, await received.Task.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task WithdrawingASideChatRetiresOnlyItsOwnRecoveredStart()
    {
        var bridge = new ActivityBridgeSnapshot(
            [new(_start.SessionId, _start.TurnId!, false, false, SideChat: true)], (_, _, _) => false);
        var source = CreateSource();
        await using (var monitor = new CodexActivityMonitor(source, readBridge: () => bridge))
        {
            await monitor.StartAsync();
            var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.SignalReceived += signal =>
            {
                if (signal.TurnId == _start.TurnId) delivered.TrySetResult();
            };
            Save(_start);
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(Assert.Single(monitor.Sessions).SideChat);
            bridge = ActivityBridgeSnapshot.Empty;
            monitor.RefreshBridge();
            Assert.Empty(monitor.Sessions);
        }
        await using var restarted = CreateSource();
        Assert.Equal(_start with { Kind = CodexActivitySignalKind.TurnStopped, Recovered = true },
            await ReadFirstSignalAsync(restarted));
    }

    [Fact]
    public async Task RestartRetiresAnInterruptedStartWithNewerHistoryWithoutReplayingResults()
    {
        var old = _start with { TimestampTicks = DateTimeOffset.FromUnixTimeSeconds(1700000000).UtcTicks };
        Save(old);
        var history = new TurnHistory();
        await using (var monitor = new CodexActivityMonitor(CreateSource(), new CodexTurnCompletionReader(history)))
        {
            var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shown = new List<CodexSessionActivity>();
            monitor.SessionsChanged += sessions =>
            {
                shown.AddRange(sessions);
                if (sessions.Count > 0) restored.TrySetResult();
            };
            await monitor.StartAsync();
            await restored.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await monitor.ReconcileAsync();
            Assert.Equal(old.SessionId, history.Request.GetProperty("threadId").GetString());
            Assert.Equal("notLoaded", history.Request.GetProperty("itemsView").GetString());
            Assert.Empty(monitor.Sessions);
            Assert.Equal(new CodexSessionActivity(old.SessionId, old.TurnId!, CodexTurnStatus.Unknown),
                Assert.Single(shown));
        }

        await using var restarted = CreateSource();
        Assert.Equal(old with { Kind = CodexActivitySignalKind.TurnStopped, Recovered = true },
            await ReadFirstSignalAsync(restarted));
    }

    [Fact]
    public async Task OversizedStateDoesNotMaskACorrectedFileWithTheSameWriteTime()
    {
        var previous = _start with { TurnId = "oversized" };
        File.WriteAllText(StateFile, JsonSerializer.Serialize(previous) + new string(' ', 4096));
        var written = File.GetLastWriteTimeUtc(StateFile);
        await using var source = CreateSource();
        var received = new TaskCompletionSource<CodexActivitySignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SignalReceived += signal => received.TrySetResult(signal);
        await source.StartAsync();
        Save(_start);
        File.SetLastWriteTimeUtc(StateFile, written);
        Assert.Equal(_start with { Recovered = true }, await received.Task.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Theory]
    [InlineData(false, 1_000)]
    [InlineData(true, 3_000)]
    [InlineData(false, 61_000)]
    public async Task UnchangedInvalidStateBacksOffButEventuallyRetries(bool permission, int due)
    {
        var valid = JsonSerializer.Serialize(_start);
        // Neither a truncated document nor a live-only permission prompt can supply a saved start.
        var invalid = permission
            ? JsonSerializer.Serialize(_start with { Kind = CodexActivitySignalKind.PermissionRequested })
            : valid[..^1] + " ";
        Assert.Equal(valid.Length, invalid.Length);
        File.WriteAllText(StateFile, invalid);
        var written = File.GetLastWriteTimeUtc(StateFile);
        await using var source = CreateSource();
        List<CodexActivitySignal> received = [];
        source.SignalReceived += received.Add;
        foreach (var tick in new[] { 0, 1_000, 3_000, 7_000, 15_000, 31_000 })
        {
            if (tick < due) await source.PollStateFilesAsync(tick);
        }

        File.WriteAllText(StateFile, valid);
        File.SetLastWriteTimeUtc(StateFile, written);
        await source.PollStateFilesAsync(due - 500);
        Assert.Empty(received);
        await source.PollStateFilesAsync(due);
        Assert.Equal(_start with { Recovered = true }, Assert.Single(received));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewStateVersionBypassesInvalidFileBackoff(bool changeLength)
    {
        var valid = JsonSerializer.Serialize(_start);
        File.WriteAllText(StateFile, changeLength ? "{" : valid[..^1] + " ");
        var written = File.GetLastWriteTimeUtc(StateFile);
        await using var source = CreateSource();
        List<CodexActivitySignal> received = [];
        source.SignalReceived += received.Add;
        await source.PollStateFilesAsync(0);

        File.WriteAllText(StateFile, valid);
        File.SetLastWriteTimeUtc(StateFile, changeLength ? written : written.AddSeconds(1));
        await source.PollStateFilesAsync(500);
        Assert.Equal(_start with { Recovered = true }, Assert.Single(received));
    }

    [Fact]
    public async Task BusyFileCanRecoverOnTheNextTickWithoutAChange()
    {
        Save(_start);
        await using var source = CreateSource();
        List<CodexActivitySignal> received = [];
        source.SignalReceived += received.Add;
        using (File.Open(StateFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await source.PollStateFilesAsync(0);
            Assert.Empty(received);
        }
        await source.PollStateFilesAsync(500);
        Assert.Equal(_start with { Recovered = true }, Assert.Single(received));
    }

    [Theory]
    [InlineData("powershell.exe")]
    [InlineData("pwsh.exe")]
    public async Task LifecycleHookReplacesTruncatedStateAtomically(string shell)
    {
        // A sharing reader keeps the old bytes. Only a replacement can publish a new snapshot.
        const string truncated = """{"Kind":""";
        File.WriteAllText(StateFile, truncated);
        using var old = new StreamReader(File.Open(StateFile, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete));
        var started = await RunLifecycleHookAsync(shell, "UserPromptSubmit");
        Assert.Equal(CodexActivitySignalKind.TurnStarted, started.Kind);
        Assert.Equal(truncated, await old.ReadToEndAsync());
        Assert.Equal(started, JsonSerializer.Deserialize<CodexActivitySignal>(File.ReadAllText(StateFile)));

        File.WriteAllText(StateFile, truncated);
        var stopped = await RunLifecycleHookAsync(shell, "Stop");
        Assert.Equal(CodexActivitySignalKind.TurnStopped, stopped.Kind);
        Assert.Equal(stopped, JsonSerializer.Deserialize<CodexActivitySignal>(File.ReadAllText(StateFile)));
        Assert.Empty(_directory.EnumerateFiles("*.tmp"));
    }

    [Fact]
    public async Task LifecycleHookHonorsANewerSnapshotAndAnotherTurnsStart()
    {
        var newer = _start with { TimestampTicks = DateTime.UtcNow.AddDays(1).Ticks };
        Save(newer);
        await RunLifecycleHookAsync("powershell.exe", "UserPromptSubmit");
        Assert.Equal(newer, JsonSerializer.Deserialize<CodexActivitySignal>(File.ReadAllText(StateFile)));

        var other = _start with { TurnId = "other" };
        Save(other);
        await RunLifecycleHookAsync("pwsh.exe", "Stop");
        Assert.Equal(other, JsonSerializer.Deserialize<CodexActivitySignal>(File.ReadAllText(StateFile)));
    }

    [Fact]
    public async Task InvalidTurnMetadataCannotBlockANewStop()
    {
        File.WriteAllText(StateFile, JsonSerializer.Serialize(new
        {
            _start.Kind, _start.SessionId, TurnId = 42, _start.TimestampTicks
        }));
        var stopped = await RunLifecycleHookAsync("pwsh.exe", "Stop");
        Assert.Equal(stopped, JsonSerializer.Deserialize<CodexActivitySignal>(File.ReadAllText(StateFile)));
    }

    [Theory]
    [InlineData("powershell.exe", false)]
    [InlineData("powershell.exe", true)]
    [InlineData("pwsh.exe", false)]
    [InlineData("pwsh.exe", true)]
    public async Task ImpossibleTimeOrMisnamedKindCannotSuppressANewStop(string shell, bool misnamed)
    {
        var invalid = misnamed
            ? JsonSerializer.Serialize(new { kind = _start.Kind, _start.SessionId, TurnId = "other", _start.TimestampTicks })
            : JsonSerializer.Serialize(_start with { TimestampTicks = long.MaxValue });
        File.WriteAllText(StateFile, invalid);
        await using var source = CreateSource();
        List<CodexActivitySignal> received = [];
        source.SignalReceived += received.Add;
        await source.PollStateFilesAsync(0);
        Assert.Empty(received);

        var stopped = await RunLifecycleHookAsync(shell, "Stop");
        await source.PollStateFilesAsync(1_000);
        Assert.Equal(stopped with { Recovered = true }, Assert.Single(received));
    }

    [Theory]
    [InlineData(FileShare.Delete)]
    [InlineData(FileShare.Read)]
    public async Task BusySnapshotIsNeverTreatedAsCorruptAndPipeDeliveryContinues(FileShare share)
    {
        Save(_start);
        using (File.Open(StateFile, FileMode.Open, FileAccess.Read, share))
            await RunLifecycleHookAsync("powershell.exe", "Stop");
        Assert.Equal(_start, JsonSerializer.Deserialize<CodexActivitySignal>(File.ReadAllText(StateFile)));
        Assert.Empty(_directory.EnumerateFiles("*.tmp"));
    }

    private async Task<CodexActivitySignal> RunLifecycleHookAsync(string shell, string eventName)
    {
        var pipe = $"StellaTide.Tests.{Guid.NewGuid():N}";
        await using var listener = new CodexActivityPipeSignalSource(pipe);
        var live = new TaskCompletionSource<CodexActivitySignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.SignalReceived += signal => live.TrySetResult(signal);
        await listener.StartAsync();
        var result = await CodexActivityPipeTests.RunHookAsync(shell,
            CodexActivityHookBridge.BuildCommand(pipe, _directory.FullName),
            JsonSerializer.Serialize(new { hook_event_name = eventName, session_id = _start.SessionId, turn_id = _start.TurnId }));
        Assert.Equal(0, result.Exit);
        Assert.Equal("""{"continue":true}""", result.Output.Trim());
        Assert.Empty(result.Error);
        return await live.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task InFlightHookHasPriorityOverRecoveryWrite()
    {
        Save(_start);
        await using var source = CreateSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        // Keep the blocking, thread-affine hook off the pool that runs the recovery checks.
        var hook = Task.Factory.StartNew(() =>
        {
            using var mutex = new Mutex(true, @"Local\StellaTide.ActivityState." + _start.SessionId);
            try
            {
                entered.SetResult();
                release.Wait(TimeSpan.FromSeconds(5));
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            source.AcknowledgeCompletion(_start);
            Assert.Equal(_start, JsonSerializer.Deserialize<CodexActivitySignal>(File.ReadAllText(StateFile)));
        }
        finally
        {
            release.Set();
            await hook;
        }
    }

    [Fact]
    public async Task LateConfirmationNeverReplacesAnotherEvent()
    {
        await using var source = CreateSource();
        CodexActivitySignal[] otherEvents =
        [
            _start with { SessionId = "another" },
            _start with { TurnId = "another" },
            _start with { TimestampTicks = _start.TimestampTicks + 1 },
            _start with { Kind = CodexActivitySignalKind.SessionEnded, TurnId = null },
            _start with { Kind = CodexActivitySignalKind.TurnStopped }
        ];
        foreach (var other in otherEvents)
        {
            Save(other);
            var before = File.ReadAllText(StateFile);
            source.AcknowledgeCompletion(_start);
            Assert.Equal(before, File.ReadAllText(StateFile));
        }
    }

    [Fact]
    public async Task MissingInvalidAndBusyFilesDoNotBlockMonitoring()
    {
        await using var source = CreateSource();
        source.AcknowledgeCompletion(_start);
        Assert.False(File.Exists(StateFile));
        var missingKind = JsonSerializer.Serialize(new { _start.SessionId, _start.TurnId, _start.TimestampTicks });
        foreach (var invalid in new[] { "{", missingKind, new string(' ', 4096) + JsonSerializer.Serialize(_start) })
        {
            File.WriteAllText(StateFile, invalid);
            source.AcknowledgeCompletion(_start);
            Assert.Equal(invalid, File.ReadAllText(StateFile));
        }

        Save(_start);
        using (File.Open(StateFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            source.AcknowledgeCompletion(_start);
        }

        Assert.Equal(_start, JsonSerializer.Deserialize<CodexActivitySignal>(File.ReadAllText(StateFile)));
        Assert.Empty(_directory.EnumerateFiles("*.tmp"));
    }

    private sealed class TurnHistory : ICodexAppServerSession
    {
        public JsonElement Request { get; private set; }
        public event EventHandler<string>? NotificationReceived;
        public event EventHandler<string>? DiagnosticMessage;

        public Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken cancellationToken)
        {
            Assert.Equal("thread/turns/list", method);
            Request = JsonSerializer.SerializeToElement(parameters);
            return Task.FromResult(JsonElement.Parse("""
                {"data":[
                  {"id":"later","status":"completed","startedAt":1700000300,"completedAt":1700000310},
                  {"id":"turn","status":"interrupted","startedAt":1700000000,"completedAt":null}
                ]}
                """));
        }

        public ValueTask DisposeAsync()
        {
            GC.KeepAlive(NotificationReceived);
            GC.KeepAlive(DiagnosticMessage);
            return ValueTask.CompletedTask;
        }
    }

    private CodexActivityPipeSignalSource CreateSource() =>
        new($"StellaTide.Tests.{Guid.NewGuid():N}", stateDirectory: _directory.FullName);

    private void Save(CodexActivitySignal signal) =>
        File.WriteAllText(StateFile, JsonSerializer.Serialize(signal));

    private static async Task<List<CodexActivitySignal>> DeliverAsync(params CodexActivitySignal[] signals)
    {
        var pipeName = $"StellaTide.Tests.{Guid.NewGuid():N}";
        await using var source = new CodexActivityPipeSignalSource(pipeName);
        var received = new List<CodexActivitySignal>();
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var marker = new CodexActivitySignal(CodexActivitySignalKind.SessionEnded, "end-of-test");
        source.SignalReceived += signal =>
        {
            if (signal == marker)
            {
                drained.SetResult();
            }
            else
            {
                received.Add(signal);
            }
        };
        await source.StartAsync();
        foreach (var signal in signals.Append(marker))
        {
            Assert.True(await CodexActivityPipeClient.TrySendAsync(signal, pipeName));
        }

        await drained.Task.WaitAsync(TimeSpan.FromSeconds(3));
        return received;
    }

    private static async Task<CodexActivitySignal> ReadFirstSignalAsync(CodexActivityPipeSignalSource source)
    {
        var first = new TaskCompletionSource<CodexActivitySignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SignalReceived += signal => first.TrySetResult(signal);
        await source.StartAsync();
        return await first.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    public void Dispose()
    {
        File.Delete(StateFile);
        _directory.Delete();
    }
}
