using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Codex.Hooks;
using StellaTide.Infrastructure.Preview;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

public sealed class WindowsSessionActivityPluginTests : IDisposable
{
    private const string Session = "11111111-1111-4111-8111-111111111111";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("StellaTide.Tests.SessionPlugin.");
    private string HooksPath => Path.Combine(_home.FullName, "hooks.json");
    private CodexHookConfigurationManager Configuration => new(HooksPath, Path.Combine(_home.FullName, "config.toml"));

    [Fact]
    public async Task DisabledPluginCanReviewRemovalWithoutStartingAListenerOrCli()
    {
        var config = Configuration;
        config.Apply(config.PlanInstall());
        var original = File.ReadAllText(HooksPath);
        const ActivityHookChangeKind uninstall = ActivityHookChangeKind.Uninstall;
        await using var plugin = new WindowsSessionActivityPlugin(() => throw new InvalidOperationException(),
            previewRemoval: () => CodexActivityHookSetupService.PrepareChange(config, uninstall),
            remove: preview => CodexActivityHookSetupService.ApplyChange(config, preview));
        await plugin.SetEnabledAsync(false, remember: false);
        Assert.False(plugin.Enabled);
        Assert.Null(plugin.Titles);
        Assert.Empty(plugin.Sessions);
        Assert.Throws<InvalidOperationException>(() => plugin.Hooks.PrepareChange(ActivityHookChangeKind.Install));
        var preview = plugin.Hooks.PrepareChange(uninstall);
        Assert.True(preview.HasChanges);
        Assert.Equal(original, File.ReadAllText(HooksPath));

        var edited = JsonNode.Parse(original)!;
        edited["keep"] = true;
        File.WriteAllText(HooksPath, edited.ToJsonString());
        Assert.Throws<InvalidOperationException>(() => plugin.Hooks.ApplyChange(preview));
        plugin.Hooks.ApplyChange(plugin.Hooks.PrepareChange(uninstall));
        Assert.True(JsonNode.Parse(File.ReadAllText(HooksPath))!["keep"]!.GetValue<bool>());
        Assert.False(plugin.Hooks.PrepareChange(uninstall).HasChanges);
    }

    [Fact]
    public async Task DisableStopsRecoveryAndDrainsBothUiReadersBeforeClosingTheirConnection()
    {
        var config = Configuration;
        config.Apply(config.PlanInstall());
        var installed = File.ReadAllText(HooksPath);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledCount = 0;
        var session = new Server(async (_, token) =>
        {
            using var registration = token.Register(() =>
            {
                if (Interlocked.Increment(ref cancelledCount) == 2) cancelled.TrySetResult();
            });
            // A late reply must be discarded even when the transport ignores cancellation.
            await release.Task.WaitAsync(Timeout, CancellationToken.None);
            return JsonElement.Parse("""{"data":[]}""");
        });
        var listener = new Listener();
        var recoveryStopped = false;
        var monitor = new CodexActivityMonitor(listener, new CodexTurnCompletionReader(session),
            TimeSpan.FromHours(1), readLocalEvents: async (_, token) =>
            {
                recovering.TrySetResult();
                try { await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token); }
                finally { recoveryStopped = true; }
                return [];
            }, readBridge: () => new([new(Session, "turn", false, true)], (_, _, _) => false));
        await using var plugin = new WindowsSessionActivityPlugin(() =>
            new(monitor, new CodexActivityHookSetupService(config, session), new CodexSessionMetadataReader(session)));
        await plugin.SetEnabledAsync(true);
        await recovering.Task.WaitAsync(Timeout);
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Assert.Single(plugin.Sessions).Status);
        var reader = Assert.IsAssignableFrom<ICodexSessionMetadataReader>(plugin.Titles);
        var title = reader.ReadAsync([Session], default);
        var status = plugin.Hooks.GetStatusAsync();
        var stop = plugin.SetEnabledAsync(false);
        try
        {
            await cancelled.Task.WaitAsync(Timeout);
            Assert.False(plugin.Enabled);
            Assert.Empty(plugin.Sessions);
            Assert.Null(plugin.Titles);
            Assert.Equal(0, session.Disposals);
        }
        finally
        {
            release.TrySetResult();
        }
        await stop.WaitAsync(Timeout);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => title);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => status);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reader.ReadAsync([Session], default));
        Assert.True(recoveryStopped);
        Assert.Equal(1, listener.Disposals);
        Assert.Equal(1, session.Disposals);
        Assert.Equal(installed, File.ReadAllText(HooksPath));
    }

    [Fact]
    public async Task RestartRechecksSavedRemindersAndTreatsAnOfflineHookStopAsHistory()
    {
        var store = new ActivityReminderStore(Path.Combine(_home.FullName, "activity-reminders.json"));
        var saved = new ActivityReminder(Session, "saved", CodexTurnStatus.Completed, DateTime.UtcNow.AddMinutes(-5).Ticks);
        store.Save([saved]);
        var state = _home.CreateSubdirectory("activity-state");
        var recovered = new TaskCompletionSource<CodexActivitySignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = false;
        var turnChecks = 0;
        CodexActivityMonitor? active = null;
        WindowsSessionActivityPlugin.Runtime Create()
        {
            var listener = new CodexActivityPipeSignalSource($"StellaTide.Tests.{Guid.NewGuid():N}",
                stateDirectory: state.FullName);
            listener.SignalReceived += signal => recovered.TrySetResult(signal);
            var server = new Server((method, _) =>
            {
                if (method == "thread/turns/list") Interlocked.Increment(ref turnChecks);
                var receipt = new { revision = "1", firstUnread = read ? null : new { type = "threadStart" } };
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                    { readStates = new Dictionary<string, object> { [Session] = receipt } }));
            });
            active = new(listener, new CodexTurnCompletionReader(server), TimeSpan.FromHours(1),
                readStateReader: new CodexReadStateReader(server), reminderStore: store);
            return new(active, new PreviewSessionActivity());
        }

        await using var plugin = new WindowsSessionActivityPlugin(Create);
        await plugin.SetEnabledAsync(true);
        var first = active!;
        await first.ReconcileAsync();
        Assert.Equal(saved.TurnId, Assert.Single(plugin.Sessions).TurnId);
        await plugin.SetEnabledAsync(false);
        Assert.Equal(saved, Assert.Single(store.Load()));

        var offline = new CodexActivitySignal(CodexActivitySignalKind.TurnStopped, "offline", "finished",
            DateTime.UtcNow.AddSeconds(-1).Ticks);
        File.WriteAllText(Path.Combine(state.FullName, "offline.json"), JsonSerializer.Serialize(offline));
        read = true;
        await plugin.SetEnabledAsync(true);
        Assert.NotSame(first, active);
        Assert.Equal(offline with { Recovered = true }, await recovered.Task.WaitAsync(Timeout));
        await active!.ReconcileAsync();
        Assert.Empty(plugin.Sessions);
        Assert.Empty(store.Load());
        Assert.Equal(0, turnChecks);
    }

    [Fact]
    public async Task RestartChecksTrustBeforeReadingLogsEvenIfInstalledCommandsHaveNotChanged()
    {
        var config = Configuration;
        config.Apply(config.PlanInstall());
        var installed = File.ReadAllText(HooksPath);
        var sessions = _home.CreateSubdirectory("sessions");
        File.WriteAllText(Path.Combine(sessions.FullName, "rollout-example.jsonl"), "{}\n");
        var trusted = true;
        var reads = 0;
        var checks = 0;
        string[] events = ["userPromptSubmit", "stop", "interrupt", "sessionEnd", "permissionRequest"];
        TaskCompletionSource? checkedLogs = null;
        WindowsSessionActivityPlugin.Runtime Create()
        {
            var checkedOnce = checkedLogs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var hooks = events.Select(eventName => new
            {
                eventName, enabled = true,
                command = eventName == "permissionRequest"
                    ? CodexActivityHookBridge.PermissionCommand : CodexActivityHookBridge.Command,
                trustStatus = trusted ? "trusted" : "untrusted"
            });
            var session = new Server((method, _) =>
            {
                if (method == "hooks/list") Interlocked.Increment(ref checks);
                return Task.FromResult(JsonSerializer.SerializeToElement(new { data = new[] { new { hooks } } }));
            });
            var setup = new CodexActivityHookSetupService(config, session, _home.FullName);
            var recovery = new LocalActivityRecovery(_home.FullName, setup, openRead: path =>
            {
                Interlocked.Increment(ref reads);
                return File.OpenRead(path);
            });
            var monitor = new CodexActivityMonitor(new Listener(), new CodexTurnCompletionReader(session),
                readLocalEvents: async (since, token) =>
                {
                    var changes = await recovery.ReadAsync(since, token);
                    checkedOnce.TrySetResult();
                    return changes;
                });
            return new(monitor, setup);
        }

        await using var plugin = new WindowsSessionActivityPlugin(Create);
        foreach (var (allowed, count) in new[] { (true, 1), (false, 1), (true, 2) })
        {
            trusted = allowed;
            await plugin.SetEnabledAsync(true);
            await checkedLogs!.Task.WaitAsync(Timeout);
            await plugin.SetEnabledAsync(false);
            Assert.Equal(count, reads);
        }
        Assert.Equal(3, checks);
        Assert.Equal(installed, File.ReadAllText(HooksPath));
    }

    [Fact]
    public async Task QuickRestartCancelsStartupAndIgnoresEventsFromThePreviousListener()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Listener(token =>
        {
            entered.SetResult();
            return Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
        });
        var second = new Listener();
        var created = 0;
        var preferences = new List<bool>();
        await using var plugin = new WindowsSessionActivityPlugin(() =>
        {
            if (++created == 2) Assert.Equal(1, first.Disposals);
            return new(new CodexActivityMonitor(created == 1 ? first : second), new PreviewSessionActivity());
        }, preferences.Add);
        var start = plugin.SetEnabledAsync(true);
        await entered.Task.WaitAsync(Timeout);
        var late = first.Capture();
        await Task.WhenAll(start, plugin.SetEnabledAsync(false), plugin.SetEnabledAsync(true)).WaitAsync(Timeout);
        Assert.True(plugin.Enabled);
        Assert.Equal([false, true], preferences);
        second.Capture()(new(CodexActivitySignalKind.TurnStarted, Session, "current"));
        late(new(CodexActivitySignalKind.TurnStarted, Session, "old"));
        Assert.Equal("current", Assert.Single(plugin.Sessions).TurnId);
        await Task.WhenAll(plugin.DisposeAsync().AsTask(), plugin.DisposeAsync().AsTask()).WaitAsync(Timeout);
        Assert.False(plugin.Enabled);
        Assert.Equal(1, second.Disposals);
        Assert.Equal([false, true], preferences);
    }

    [Fact]
    public async Task BusyPipeFailsStartupAndReleasesTheSessionBeforeRetry()
    {
        var pipe = $"StellaTide.Tests.{Guid.NewGuid():N}";
        var sessions = new List<Server>();
        var writes = new List<bool>();
        await using var plugin = new WindowsSessionActivityPlugin(() =>
        {
            var session = new Server((_, _) => Task.FromResult(JsonElement.Parse("""{"data":[]}""")));
            sessions.Add(session);
            return new(new CodexActivityMonitor(new CodexActivityPipeSignalSource(pipe),
                new CodexTurnCompletionReader(session)), new PreviewSessionActivity());
        }, writes.Add);

        using (new NamedPipeServerStream(pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => plugin.SetEnabledAsync(true));
            Assert.False(plugin.Enabled);
            Assert.True(plugin.StartFailed);
            Assert.Equal(1, Assert.Single(sessions).Disposals);
            Assert.Empty(writes);
        }

        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        plugin.Changed += () =>
        {
            if (plugin.Sessions.Count != 0) received.TrySetResult();
        };
        await plugin.SetEnabledAsync(true);
        Assert.False(plugin.StartFailed);
        await Task.WhenAll(plugin.SetEnabledAsync(false, remember: false), plugin.SetEnabledAsync(true, remember: false))
            .WaitAsync(Timeout);
        Assert.Equal(1, sessions[1].Disposals);
        Assert.True(await CodexActivityPipeClient.TrySendAsync(
            new(CodexActivitySignalKind.TurnStarted, Session, "turn"), pipe));
        await received.Task.WaitAsync(Timeout);
        await plugin.SetEnabledAsync(false);
        Assert.Equal([true, false], writes);
        Assert.Equal(3, sessions.Count);
        Assert.All(sessions, session => Assert.Equal(1, session.Disposals));
        using var available = new NamedPipeServerStream(pipe, PipeDirection.Out, 1);
    }

    [Fact]
    public async Task ExitDuringStartupCancelsTheListenerWithoutSavingOrShowingAnError()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = new Listener(token =>
        {
            entered.TrySetResult();
            return Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
        });
        var writes = new List<bool>();
        await using var plugin = new WindowsSessionActivityPlugin(() =>
            new(new CodexActivityMonitor(listener), new PreviewSessionActivity()), writes.Add);
        var start = plugin.SetEnabledAsync(true);
        Assert.True(plugin.Starting);
        await entered.Task.WaitAsync(Timeout);
        Assert.False(plugin.Enabled);
        await Task.WhenAll(start, plugin.DisposeAsync().AsTask()).WaitAsync(Timeout);
        Assert.False(plugin.Enabled);
        Assert.False(plugin.Starting);
        Assert.False(plugin.StartFailed);
        Assert.Equal(1, listener.Disposals);
        Assert.Empty(writes);
        Assert.Throws<ObjectDisposedException>(() => plugin.Hooks.PrepareChange(ActivityHookChangeKind.Uninstall));
    }

    [Fact]
    public async Task FailedStartupIsDisposedAndDoesNotPreventRetry()
    {
        var failed = new Listener(_ => throw new IOException());
        var success = new Listener();
        var writes = new List<bool>();
        var attempts = 0;
        await using var plugin = new WindowsSessionActivityPlugin(() =>
            new(new CodexActivityMonitor(++attempts == 1 ? failed : success), new PreviewSessionActivity()), writes.Add);
        var observedFailure = false;
        plugin.Changed += () => observedFailure |= plugin.StartFailed;
        await Assert.ThrowsAsync<IOException>(() => plugin.SetEnabledAsync(true));
        Assert.Equal(1, failed.Disposals);
        Assert.Empty(writes);
        Assert.False(plugin.Enabled);
        Assert.True(observedFailure);
        Assert.True(plugin.StartFailed);
        Assert.False(plugin.Starting);
        await plugin.SetEnabledAsync(true);
        await plugin.SetEnabledAsync(true, remember: false);
        Assert.False(plugin.StartFailed);
        Assert.False(plugin.Starting);
        Assert.Equal(2, attempts);
        Assert.Equal([true], writes);
    }

    [Fact]
    public async Task MissingPreferenceDefaultsOnAndFailedSaveLeavesTheCurrentRunStopped()
    {
        var path = Path.Combine(_home.FullName, "preference");
        var preference = new SessionActivityPreferenceStore(path);
        Assert.True(preference.Load());
        var preview = new PreviewSessionActivity();
        await using var plugin = new WindowsSessionActivityPlugin(() =>
            new(new CodexActivityMonitor(preview), preview), preference.Save);
        await plugin.SetEnabledAsync(true, remember: false);
        Assert.False(File.Exists(path));
        preference.Save(true);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAsync<IOException>(() => plugin.SetEnabledAsync(false));
        }
        Assert.False(plugin.Enabled);
        Assert.True(preference.Load());
        Assert.Empty(_home.EnumerateFiles("*.tmp"));
        await plugin.SetEnabledAsync(false);
        Assert.False(new SessionActivityPreferenceStore(path).Load());
        File.WriteAllText(path, "invalid");
        Assert.False(preference.Load());
    }

    private sealed class Listener(Func<CancellationToken, Task>? start = null) : ICodexActivitySignalSource
    {
        public event Action<CodexActivitySignal>? SignalReceived;
        public int Disposals { get; private set; }
        public Action<CodexActivitySignal> Capture() => SignalReceived!;
        public Task StartAsync(CancellationToken cancellationToken = default) =>
            start?.Invoke(cancellationToken) ?? Task.CompletedTask;
        public void AcknowledgeCompletion(CodexActivitySignal start) { }
        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }

    private sealed class Server(Func<string, CancellationToken, Task<JsonElement>> request) : ICodexAppServerSession
    {
        public event EventHandler<string>? NotificationReceived { add { } remove { } }
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }
        public int Disposals { get; private set; }
        public Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken cancellationToken) =>
            request(method, cancellationToken);
        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }

    public void Dispose() => _home.Delete(recursive: true);
}
