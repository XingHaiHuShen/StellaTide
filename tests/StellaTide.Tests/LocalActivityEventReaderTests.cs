using System.IO;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Tests;

public sealed class LocalActivityEventReaderTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("StellaTide.Tests.Activity.");
    private readonly DateTime _started = DateTime.UtcNow.AddMinutes(-1);
    private readonly string _session = Guid.NewGuid().ToString();
    private readonly LocalActivityEventReader _reader;

    public LocalActivityEventReaderTests() => _reader = new(_home.FullName);

    [Fact]
    public async Task RecoveryOnlyReadsWhenTrustedAndCatchesUpAfterATemporaryOutage()
    {
        var hooks = new FakeSetup();
        var path = Path.Combine(_home.FullName, "hooks.json");
        var recovery = new LocalActivityRecovery(_home.FullName, hooks);
        Task<IReadOnlyList<CodexActivitySignal>> ReadAsync() =>
            recovery.ReadAsync(_started, CancellationToken.None);
        var file = Create(_session);
        Append(file, Event("task_started", "a", 1));
        Assert.Empty(await ReadAsync());
        Assert.Equal(0, hooks.Calls);
        File.WriteAllText(path, "{}");
        Assert.Empty(await ReadAsync());
        Assert.Equal(1, hooks.Calls);
        hooks.State = ActivityHookSetupState.Active;
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-10));
        var restored = Assert.Single(await ReadAsync());
        Assert.True(restored.Recovered);
        Assert.Empty(await ReadAsync());
        Assert.Equal(2, hooks.Calls);
        hooks.State = ActivityHookSetupState.InstalledStatusUnavailable;
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-9));
        Append(file, Event("task_complete", "a", 90), Event("task_started", "b", 91),
            Event("task_complete", "b", 92));
        Assert.Empty(await ReadAsync());
        Assert.Empty(await ReadAsync());
        hooks.State = ActivityHookSetupState.Active;
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-8));
        Assert.Equal(["a", "b", "b"], (await ReadAsync()).Select(item => item.TurnId));
        hooks.State = ActivityHookSetupState.HooksDisabled;
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-7));
        Append(file, Event("task_started", "c", 93));
        Assert.Empty(await ReadAsync());
    }

    private sealed class FakeSetup : IActivityHookSetupService
    {
        public int Calls { get; private set; }
        public bool BaseHooksTrusted { get; init; }
        public ActivityHookSetupState State { get; set; } = ActivityHookSetupState.ApprovalRequired;
        public Task<ActivityHookSetupStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ActivityHookSetupStatus(State)
            {
                LifecycleHooksActive = BaseHooksTrusted || State == ActivityHookSetupState.Active
            });
        }

        public ActivityHookChangePreview PrepareChange(ActivityHookChangeKind kind) => throw new NotSupportedException();
        public void ApplyChange(ActivityHookChangePreview preview) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(ActivityHookSetupState.UpdateRequired)]
    [InlineData(ActivityHookSetupState.ApprovalRequired)]
    [InlineData(ActivityHookSetupState.InstalledStatusUnavailable)]
    public async Task RecoveryWorksWhileOnlyThePermissionHookIsUnavailable(ActivityHookSetupState state)
    {
        File.WriteAllText(Path.Combine(_home.FullName, "hooks.json"), "{}");
        var setup = new FakeSetup { State = state, BaseHooksTrusted = true };
        var recovery = new LocalActivityRecovery(_home.FullName, setup);
        Append(Create(_session), Event("task_started", "live", 1));
        var signal = Assert.Single(await recovery.ReadAsync(_started, CancellationToken.None));
        Assert.Equal(Signal("live", 1), signal);
    }

    [Fact]
    public void ToolCompletionsAreKeptSeparateFromOtherProgressInTheSameRead()
    {
        string Item(string type, int seconds) => JsonSerializer.Serialize(new
        {
            timestamp = _started.AddSeconds(seconds),
            type = "event_msg",
            payload = new { type = "item_completed", turn_id = "active", item = new { type, output = "private" } }
        });
        Append(Create(_session), Item("UserMessage", 1), Item("CommandExecution", 2),
            Item("FileChange", 3), Item("McpToolCall", 4), Item("AgentMessage", 5));
        var signals = Read();
        Assert.Equal(Signal("active", 1), signals[0]);
        Assert.Equal(4, signals.Count);
        for (var i = 1; i < signals.Count; i++)
        {
            Assert.Equal(Signal("active", i + 1) with { Kind = CodexActivitySignalKind.ToolCompleted }, signals[i]);
        }
        Assert.Empty(Read());
    }

    [Fact]
    public void OnlyAPairedBatchInTheSameThreadAndTurnCanResolveApproval()
    {
        var file = Create(_session);
        string Marker(string threadId, string turn, int seconds) => JsonSerializer.Serialize(new
        {
            timestamp = _started.AddSeconds(seconds), type = "token_usage_record",
            payload = new { thread_id = threadId, turn_id = turn }
        });
        string Drained(int seconds) => JsonSerializer.Serialize(new
        {
            timestamp = _started.AddSeconds(seconds), type = "event_msg", payload = new { type = "token_count" }
        });
        Append(file, Event("task_started", "one", 1), Drained(2), Marker("another", "one", 3),
            Drained(4), Marker(_session, "old", 5), Drained(6), Marker(_session, "one", 7));
        Assert.Equal(Signal("one", 1), Assert.Single(Read()));
        Append(file, Drained(8), Drained(9));
        Assert.Equal(Signal("one", 8) with { Kind = CodexActivitySignalKind.ToolBatchCompleted }, Assert.Single(Read()));
        Append(file, Marker(_session, "one", 10), Event("task_complete", "one", 11), Drained(12),
            Event("task_started", "two", 13), Drained(14));
        Assert.Equal([Signal("one", 11, stopped: true), Signal("two", 13)], Read());
    }

    [Fact]
    public void RecoversOnlyTheUnfinishedTurnAndResumesWithNewProgress()
    {
        var file = Create(_session);
        Append(file, Event("task_started", "done", -6), Event("task_complete", "done", -5),
            Event("task_started", "pending", -4), Event("item_completed", "pending", -3));
        Assert.Equal(Signal("pending", -3), Assert.Single(Read()));
        Assert.Empty(Read());

        Append(file, Event("item_completed", "pending", 1), Event("item_completed", "pending", 2));
        Assert.Equal(Signal("pending", 1), Assert.Single(Read()));

        Append(file, Event("item_completed", "pending", 3), Event("task_complete", "pending", 4),
            Event("task_complete", "pending", 5), Event("item_completed", "pending", 6));
        Assert.Equal([Signal("pending", 3), Signal("pending", 4, stopped: true)], Read());
        Assert.Empty(Read());
    }

    [Fact]
    public void DetectsAShortTurnBetweenPollsAndCanRecoverAMissingStart()
    {
        var file = Create(_session);
        Append(file, Event("task_started", "past", -2), Event("turn_aborted", "past", -1));
        Assert.Equal(Signal("past", -1, stopped: true), Assert.Single(Read()));
        Assert.Empty(Read());
        Append(file, Event("turn_started", "a", 0), Event("turn_started", "a", 1),
            Event("item_completed", "a", 2), Event("turn_complete", "a", 3),
            Event("item_completed", "b", 4), Event("turn_aborted", "b", 5));
        Assert.Equal([Signal("a", 0), Signal("a", 3, stopped: true),
            Signal("b", 4), Signal("b", 5, stopped: true)], Read());
        File.SetLastWriteTimeUtc(file, _started.AddSeconds(10));
        Assert.Empty(Read());
    }

    [Fact]
    public void DelayedStopCannotSuppressStartupRecoveryOfANewerTurn()
    {
        var file = Create(_session);
        Append(file, Event("task_started", "older", -8), Event("task_started", "newer", -4),
            Event("task_complete", "older", -1));
        Assert.Equal(Signal("newer", -4), Assert.Single(Read()));
        Append(file, Event("task_started", "newer", 1));
        Assert.Equal(Signal("newer", 1), Assert.Single(Read()));
    }

    [Fact]
    public void WaitsForCompleteSessionMetadataBeforeTrustingActivity()
    {
        var file = Create(_session);
        var header = File.ReadAllText(file);
        File.WriteAllText(file, header[..1000]);
        Assert.Empty(Read());
        File.AppendAllText(file, header[1000..] + Event("task_started", "new", 1) + "\n");
        Assert.Equal(Signal("new", 1), Assert.Single(Read()));
    }

    [Fact]
    public void IgnoresOldHistorySubagentsArchivesAndMismatchedSessionMetadata()
    {
        Append(Create(_session), Event("task_started", "old", -3600));
        var start = Event("task_started", "new", 1);
        Append(Create(Guid.NewGuid().ToString(), source: new { subagent = new { thread_spawn = true } }), start);
        Append(Create(Guid.NewGuid().ToString(), folder: "archived_sessions"), start);
        Append(Create(Guid.NewGuid().ToString(), metadataId: _session), start);
        Assert.Empty(Read());
    }

    [Fact]
    public void SkipsUnrelatedContentMalformedEventsAndNestedTaskNames()
    {
        var file = Create(_session);
        Append(file, "{invalid", Event("error", "a", 1), Event("task_started", "", 2),
            Event("task_started", "a", 3, envelope: "response_item"),
            Event("user_message", "a", 4, content: Event("task_started", "a", 5)),
            """{"timestamp":"invalid","type":"event_msg","payload":{"type":"task_started","turn_id":"a"}}""",
            """{"timestamp":"2026-10-01T00:00:00Z","type":"event_msg","payload":{"type":"task_started"}}""");
        Assert.Empty(Read());
        Append(file, Event("task_started", "b", 6, content: "private"));
        Assert.Equal(Signal("b", 6), Assert.Single(Read()));
    }

    [Fact]
    public void FindsCurrentActivityNearEndOfLargeFileAndWaitsForWholeLines()
    {
        var file = Create(_session);
        Append(file, Event("task_started", "a", 1), new string('x', 2_000_000), Event("item_completed", "a", 2));
        Assert.Equal(Signal("a", 2), Assert.Single(Read()));
        var stop = Event("task_complete", "a", 3, content: new string('x', 160_000));
        File.AppendAllText(file, stop[..120_000]);
        Assert.Empty(Read());
        Assert.Empty(Read());
        File.AppendAllText(file, stop[120_000..]);
        Assert.Empty(Read());
        File.AppendAllText(file, "\r\n");
        Assert.Equal(Signal("a", 3, stopped: true), Assert.Single(Read()));
        Assert.Empty(Read());
    }

    [Fact]
    public void CatchesUpAfterLargeAppendAndTruncation()
    {
        var file = Create(_session);
        Append(file, Event("task_started", "a", 1));
        Assert.Equal(Signal("a", 1), Assert.Single(Read()));
        Append(file, new string('x', 800_000), new string('y', 800_000), Event("turn_aborted", "a", 2));
        var signals = Read().Concat(Read());
        Assert.Equal(Signal("a", 2, stopped: true), Assert.Single(signals));
        Append(Create(_session), Event("task_started", "b", 3));
        Assert.Equal(Signal("b", 3), Assert.Single(Read()));
    }

    [Fact]
    public void MissingOrLockedFilesDoNotBlockOtherSessions()
    {
        Assert.Empty(Read());
        var locked = Create(_session);
        Append(locked, Event("task_started", "a", 1));
        var second = Guid.NewGuid().ToString();
        Append(Create(second), Event("task_started", "b", 2));
        using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(second, Assert.Single(Read()).SessionId);
        }
        Assert.Equal(Signal("a", 1), Assert.Single(Read()));
        Assert.Throws<OperationCanceledException>(() => _reader.ReadChanges(_started, new CancellationToken(true)));
    }

    private string Create(string session, string folder = "sessions", object? source = null, string? metadataId = null)
    {
        var directory = _home.CreateSubdirectory(Path.Combine(folder, "2026", "01", "01"));
        var file = Path.Combine(directory.FullName, $"rollout-2026-01-01T00-00-00-{session}.jsonl");
        var header = JsonSerializer.Serialize(new
        {
            type = "session_meta",
            payload = new { id = metadataId ?? session, source = source ?? "cli", instructions = new string('x', 24_000) }
        });
        File.WriteAllText(file, header + "\n");
        return file;
    }

    private string Event(string type, string turn, int seconds, string envelope = "event_msg", string? content = null) =>
        JsonSerializer.Serialize(new
        {
            timestamp = _started.AddSeconds(seconds),
            id = "extra-field",
            type = envelope,
            payload = new { type, turn_id = turn, content }
        });

    private static void Append(string file, params string[] lines) =>
        File.AppendAllText(file, string.Join('\n', lines) + "\n");

    private CodexActivitySignal Signal(string turn, int seconds, bool stopped = false) =>
        new(stopped ? CodexActivitySignalKind.TurnStopped : CodexActivitySignalKind.TurnStarted,
            _session, turn, _started.AddSeconds(seconds).Ticks, seconds < 0);

    private IReadOnlyList<CodexActivitySignal> Read() => _reader.ReadChanges(_started, CancellationToken.None);

    public void Dispose() => _home.Delete(recursive: true);
}
