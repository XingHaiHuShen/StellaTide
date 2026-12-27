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
    public void AcceptedAsyncDeliveryAndParallelToolProgressAreNotUserAnswers()
    {
        var file = Create(_session);
        Append(file, Event("task_started", "turn", 1), Ask("first", 2, 2),
            Output("first", 3), Event("item_completed", "turn", 4));
        Assert.Equal([null, true], Read().Select(signal => signal.QuestionsPending));
        Append(file, Ask("second", 1, 5), Reply("first", 1, 6), Reply("second", 0, 7));
        Assert.True(Assert.Single(Read()).QuestionsPending);
        Append(file, Reply("first", 1, 8), Reply("first", 2, 9), Reply("foreign", 0, 10),
            Reply("first", 0, 11, "other"), Ask("second", 1, 12));
        Assert.Empty(Read());
        Append(file, Reply("first", 0, 13, response: true), Reply("first", 0, 14));
        var done = Assert.Single(Read());
        Assert.Equal(Signal("turn", 13) with { QuestionsPending = false }, done);
        Assert.DoesNotContain("QuestionsPending", JsonSerializer.Serialize(done), StringComparison.Ordinal);
        Assert.Null(JsonSerializer.Deserialize<CodexActivitySignal>(
            """{"Kind":0,"SessionId":"s","TurnId":"t","QuestionsPending":true}""")!.QuestionsPending);
    }

    [Fact]
    public void SyncCallsMatchOnlyTheirOwnOutputAndCoexistWithPendingAsyncQuestions()
    {
        var file = Create(_session);
        Append(file, Event("task_started", "turn", 1), SyncAsk("sync", 2), Ask("async", 1, 3),
            Output("async", 4), Output("foreign", 5), Output("sync", 6, "other"));
        Assert.Equal([null, true], Read().Select(signal => signal.QuestionsPending));
        Append(file, Reply("async", 0, 7));
        Assert.True(Assert.Single(Read()).QuestionsPending);
        Append(file, Output("sync", 8), Output("sync", 9));
        Assert.False(Assert.Single(Read()).QuestionsPending);
    }

    [Fact]
    public void SyncCallRequiresAnActiveTurnOrProtocolOwner()
    {
        var file = Create(_session);
        Append(file, SyncAsk("missing", 1), Output("missing", 2));
        Assert.Empty(Read());
        Append(file, SyncAsk("in_progress", 3, "turn"), Output("in_progress", 4));
        Assert.Equal([true, false], Read().Select(signal => signal.QuestionsPending));
        Append(file, Event("turn_aborted", "turn", 5), SyncAsk("late", 6), Ask("late", 1, 7));
        Assert.Equal(Signal("turn", 5, stopped: true), Assert.Single(Read()));
    }

    [Fact]
    public void OnlyTheCurrentTurnInThisSessionCanRestoreOrResolveQuestions()
    {
        var file = Create(_session);
        Append(file, Ask("past", 1, -9), Event("turn_complete", "turn", -8),
            Ask("open", 1, -6, "next"), Event("item_completed", "next", -1));
        Assert.Equal(Signal("next", -1) with { QuestionsPending = true }, Assert.Single(Read()));
        Append(file, Reply("open", 0, 1), Ask("foreign", 1, 2, "next", Guid.NewGuid().ToString()),
            Reply("past", 0, 3, "next"));
        Assert.Empty(Read());
        Append(file, Event("task_started", "new", 4), Reply("open", 0, 5, "next"));
        Assert.Equal(Signal("new", 4), Assert.Single(Read()));
        Append(file, Ask("new_question", 1, 6, "new"), Event("turn_aborted", "new", 7));
        Assert.Equal([true, null], Read().Select(signal => signal.QuestionsPending));
        Assert.Equal(Signal("new", 7, stopped: true) with { Recovered = true },
            Assert.Single(new LocalActivityEventReader(_home.FullName).ReadChanges(_started.AddSeconds(8), default)));
    }

    [Fact]
    public void LateProgressFromAPreviousTurnCannotDiscardAPendingQuestion()
    {
        var file = Create(_session);
        Append(file, Event("task_started", "a", 1), Event("task_complete", "a", 2),
            Event("task_started", "b", 3), Event("task_started", "turn", 4), Ask("q", 1, 5));
        Assert.True(Read()[^1].QuestionsPending);
        Append(file, Event("item_completed", "a", 6), Event("item_completed", "b", 7), Reply("q", 0, 8));
        Assert.Equal(Signal("turn", 8) with { QuestionsPending = false }, Assert.Single(Read()));
        Append(file, Event("item_completed", "new", 9));
        Assert.Equal(Signal("new", 9), Assert.Single(Read()));
    }

    [Fact]
    public void AQuestionSurvivesAFragmentedReceiptAndOversizedUnrelatedOutput()
    {
        var file = Create(_session);
        Append(file, Ask("call", 1, 1));
        Assert.True(Assert.Single(Read()).QuestionsPending);
        var receipt = Reply("call", 0, 2);
        File.AppendAllText(file, new string('x', 1_100_000) + "\n" + receipt[..^2]);
        Assert.Empty(Read());
        Assert.Empty(Read());
        File.AppendAllText(file, receipt[^2..] + "\n");
        Assert.False(Assert.Single(Read()).QuestionsPending);
    }

    private string Rollout(object payload, int seconds, string type = "event_msg") =>
        JsonSerializer.Serialize(new { timestamp = _started.AddSeconds(seconds), type, payload });

    private string Ask(string call, int count, int seconds, string turn = "turn", string? thread = null) =>
        Rollout(new
        {
            type = "item_completed", turn_id = turn, thread_id = thread ?? _session,
            item = new { type = "AgentMessage", id = call, delivery = "async", questions = Enumerable.Repeat(new { }, count) }
        }, seconds);

    private string SyncAsk(string call, int seconds, string? owner = null) =>
        Rollout(new
        {
            type = "function_call", name = "request_user_input", call_id = call,
            internal_chat_message_metadata_passthrough = owner is null ? null : new { turn_id = owner }
        }, seconds, "response_item");

    private string Output(string call, int seconds, string? owner = null) =>
        Rollout(new
        {
            type = "function_call_output", call_id = call, output = """{"accepted":true}""",
            internal_chat_message_metadata_passthrough = owner is null ? null : new { turn_id = owner }
        }, seconds, "response_item");

    private string Reply(string call, int index, int seconds, string turn = "turn", bool response = false)
    {
        var questionItemId = JsonSerializer.Serialize(new object[] { "request_user_input_async", call, index });
        var body = JsonSerializer.Serialize(new[] { new { questionItemId, question = "?", answer = "..." } });
        var text = $"<send_user_message_question_reply>\n{body}\n</send_user_message_question_reply>";
        return response
            ? Rollout(new
            {
                type = "message", role = "user", content = new[] { new { type = "input_text", text } },
                internal_chat_message_metadata_passthrough = new { turn_id = turn }
            }, seconds, "response_item")
            : Rollout(new
            {
                type = "item_completed", turn_id = turn, thread_id = _session,
                item = new { type = "UserMessage", content = new[] { new { type = "text", text } } }
            }, seconds);
    }

    [Fact]
    public async Task TrustedRecoverySkipsRejectedFilesAndRetriesThemWithoutLosingOtherSessions()
    {
        File.WriteAllText(Path.Combine(_home.FullName, "hooks.json"), "{}");
        var blocked = Create(_session);
        Append(blocked, Event("task_started", "one", 1));
        var other = Guid.NewGuid().ToString();
        Append(Create(other), Event("task_started", "two", 2));

        var deny = true;
        var setup = new FakeSetup { State = ActivityHookSetupState.Active };
        var recovery = new LocalActivityRecovery(_home.FullName, setup, openRead: path =>
            deny && path == blocked ? throw new IOException() : File.OpenRead(path));
        Assert.Equal(other, Assert.Single(await recovery.ReadAsync(_started, default)).SessionId);
        deny = false;
        Assert.Equal(Signal("one", 1), Assert.Single(await recovery.ReadAsync(_started, default)));
        Assert.Empty(await recovery.ReadAsync(_started, default));
    }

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

    [Fact]
    public async Task TrustCheckTimeoutPausesRecoveryWithoutDiscardingTheCursor()
    {
        var setup = new FakeSetup { State = ActivityHookSetupState.Active };
        var path = Path.Combine(_home.FullName, "hooks.json");
        File.WriteAllText(path, "{}");
        var recovery = new LocalActivityRecovery(_home.FullName, setup);
        var file = Create(_session);
        Append(file, Event("task_started", "a", 1));
        Assert.Single(await recovery.ReadAsync(_started, default));

        setup.Stall = true;
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-10));
        Append(file, Event("task_complete", "a", 2));
        using (var cancel = new CancellationTokenSource())
        {
            var aborted = recovery.ReadAsync(_started, cancel.Token);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => aborted);
        }
        Assert.Empty(await recovery.ReadAsync(_started, default).WaitAsync(TimeSpan.FromSeconds(15)));
        setup.Stall = false;
        Assert.Empty(await recovery.ReadAsync(_started, default));
        Assert.Equal(3, setup.Calls);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-5));
        Assert.Equal("a", Assert.Single(await recovery.ReadAsync(_started, default)).TurnId);
    }

    private sealed class FakeSetup : IActivityHookSetupService
    {
        public int Calls { get; private set; }
        public bool Stall { get; set; }
        public bool BaseHooksTrusted { get; init; }
        public ActivityHookSetupState State { get; set; } = ActivityHookSetupState.ApprovalRequired;
        public async Task<ActivityHookSetupStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Stall) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new ActivityHookSetupStatus(State)
            {
                LifecycleHooksActive = BaseHooksTrusted || State == ActivityHookSetupState.Active
            };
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrustedLogRecoveryFindsTheMainTurnWithoutAStartHook(bool extraId)
    {
        File.WriteAllText(Path.Combine(_home.FullName, "hooks.json"), "{}");
        var recovery = new LocalActivityRecovery(_home.FullName, new FakeSetup { State = ActivityHookSetupState.Active });
        Task<IReadOnlyList<CodexActivitySignal>> Poll() => recovery.ReadAsync(_started, default);
        var suffix = extraId ? $"_{Guid.NewGuid():D}" : "";
        var file = Create(_session + suffix, metadataId: _session);

        Append(file, Event("task_started", "live", 1));
        Assert.Equal(Signal("live", 1), Assert.Single(await Poll()));
        Assert.Empty(await Poll());
        Append(file, Rollout(new
        {
            type = "item_completed", thread_id = _session, turn_id = "live", item = new { type = "CommandExecution" }
        }, 2));
        Assert.Equal(Signal("live", 2) with { Kind = CodexActivitySignalKind.ToolCompleted }, Assert.Single(await Poll()));
        Append(file, Event("task_complete", "live", 3));
        Assert.Equal(Signal("live", 3, stopped: true), Assert.Single(await Poll()));
        Assert.Empty(await Poll());
    }

    [Fact]
    public void ExtraIdCannotOwnProgressOrOverrideTheHeader()
    {
        var extra = Guid.NewGuid().ToString("D").ToUpperInvariant();
        var file = Create($"{_session.ToUpperInvariant()}_{extra}", metadataId: _session);
        Append(file, Rollout(new { type = "item_completed", thread_id = extra, turn_id = "foreign" }, 1));
        Append(Create($"{extra}_{_session}", metadataId: _session), Event("task_started", "wrong", 2));
        Assert.Empty(Read());

        // The start may already have scrolled out of the bounded tail.
        Append(file, Rollout(new { type = "item_completed", thread_id = _session, turn_id = "live" }, 3));
        Assert.Equal(Signal("live", 3), Assert.Single(Read()));
    }

    [Fact]
    public void ExtraIdDoesNotAllowReplayedSubagentsOrStaleHistory()
    {
        string Log(object? source = null) => Create($"{_session}_{Guid.NewGuid():D}", source: source, metadataId: _session);
        Append(Log("subagent"), Event("task_started", "agent", 1));
        Append(Log(new { subagent = new { thread_spawn = true } }), Event("task_started", "copy", 2));
        Append(Log(), Event("task_started", "old", -3600));
        Assert.Empty(Read());
    }

    [Fact]
    public void RejectsMalformedOrRepeatedExtraIds()
    {
        var extra = Guid.NewGuid();
        string[] suffixes = ["", "invalid", $"{extra:N}", $"{extra:B}", $" {extra:D}", $"{extra:D} ",
            $"{extra:D}_{Guid.NewGuid():D}", "0x123456-1234-1234-1234-1234567890ab"];
        foreach (var suffix in suffixes)
        {
            Append(Create($"{_session}_{suffix}", metadataId: _session), Event("task_started", "bad", 1));
        }
        Assert.Empty(Read());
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
    public void AppendWithMirroredFileTimesKeepsTheCursorButRevalidatesTheOwner()
    {
        var file = Create(_session);
        void Stamp(int seconds)
        {
            var stamp = _started.AddSeconds(seconds);
            File.SetCreationTimeUtc(file, stamp);
            File.SetLastWriteTimeUtc(file, stamp);
        }

        Append(file, Event("task_started", "live", 1), SyncAsk("question", 2));
        Stamp(3);
        Assert.Equal([null, true], Read().Select(signal => signal.QuestionsPending));
        Append(file, Output("question", 4));
        Stamp(5);
        Assert.False(Assert.Single(Read()).QuestionsPending);
        Stamp(6);
        Assert.Empty(Read());

        // A longer replacement that reuses the filename must still prove its identity.
        Append(Create(_session, metadataId: Guid.NewGuid().ToString()), new string('x', 10_000),
            Event("task_started", "other", 7));
        Stamp(8);
        Assert.Empty(Read());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrustedRecoveryDetectsGrowthWhileLastWriteTimeStillPredatesStartup(bool extraId)
    {
        File.WriteAllText(Path.Combine(_home.FullName, "hooks.json"), "{}");
        var stale = _started.AddHours(-3);
        var file = Create(extraId ? $"{_session}_{Guid.NewGuid():D}" : _session, metadataId: _session);
        Append(file, Event("task_started", "old", -10_800));
        File.SetLastWriteTimeUtc(file, stale);
        var opened = 0;
        var hooks = new FakeSetup { State = ActivityHookSetupState.Active };
        var recovery = new LocalActivityRecovery(_home.FullName, hooks, openRead: path =>
        {
            opened++;
            return File.OpenRead(path);
        });
        Task<IReadOnlyList<CodexActivitySignal>> Poll() => recovery.ReadAsync(_started, default);
        Assert.Empty(await Poll());
        Assert.Empty(await Poll());
        Assert.Equal(0, opened);

        Append(file, Event("task_started", "live", 1));
        File.SetLastWriteTimeUtc(file, stale);
        Assert.Equal(Signal("live", 1), Assert.Single(await Poll()));
        Assert.Empty(await Poll());
        Assert.Equal(1, opened);
        Append(file, Event("task_complete", "live", 2));
        File.SetLastWriteTimeUtc(file, stale);
        Assert.Equal(Signal("live", 2, stopped: true), Assert.Single(await Poll()));
        Assert.Empty(await Poll());
        Assert.Equal(2, opened);
    }

    [Fact]
    public void LockedOldRolloutResumesFromTheObservedLengthAcrossSeveralWindows()
    {
        var stale = _started.AddDays(-1);
        var file = Create(_session);
        Append(file, Event("task_started", "before", -1));
        File.SetLastWriteTimeUtc(file, stale);
        Assert.Empty(Read());

        // The start is outside the final MiB. A failed open must not consume it.
        var padding = new string('x', 550_000);
        Append(file, Event("task_started", "live", 1), padding, padding, Event("task_complete", "live", 2));
        File.SetLastWriteTimeUtc(file, stale);
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Empty(Read());
        Assert.Equal(Signal("live", 1), Assert.Single(Read()));
        Assert.Equal(Signal("live", 2, stopped: true), Assert.Single(Read()));
        Assert.Empty(Read());
    }

    [Fact]
    public void DeferredGrowthRemainsPendingWhenTheScanBudgetRunsOut()
    {
        var stale = _started.AddDays(-1);
        var files = Enumerable.Range(0, 8).Select(_ => Create(Guid.NewGuid().ToString())).ToArray();
        foreach (var file in files) File.SetLastWriteTimeUtc(file, stale);
        Assert.Empty(Read());
        var padding = new string('x', 1_040_000);
        foreach (var file in files)
        {
            Append(file, padding, Event("task_started", "now", 1));
            File.SetLastWriteTimeUtc(file, stale);
        }
        var first = Read();
        Assert.InRange(first.Count, 1, files.Length - 1);
        var both = first.Concat(Read()).ToArray();
        Assert.Equal(files.Length, both.Length);
        Assert.Equal(files.Length, both.Select(signal => signal.SessionId).Distinct().Count());
        Assert.Empty(Read());
    }

    [Fact]
    public void ReappearingHistoryGetsAFreshBaselineAndGrowthStillChecksTheHeader()
    {
        var stale = _started.AddDays(-1);
        var file = Create(_session);
        File.SetLastWriteTimeUtc(file, stale);
        var opens = 0;
        var reader = new LocalActivityEventReader(_home.FullName, path =>
        {
            opens++;
            return File.OpenRead(path);
        });
        void Poll() => Assert.Empty(reader.ReadChanges(_started, default));
        Poll();
        File.Move(file, file + ".archived");
        Poll();
        Create(_session, source: "subagent");
        Append(file, Event("task_started", "copy", 1));
        File.SetLastWriteTimeUtc(file, stale);
        Poll();
        Assert.Equal(0, opens);
        Append(file, Event("item_completed", "copy", 2));
        File.SetLastWriteTimeUtc(file, stale);
        Poll();
        Assert.Equal(1, opens);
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
