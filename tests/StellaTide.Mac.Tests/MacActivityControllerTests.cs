using System.Text;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;
using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Views;

namespace StellaTide.Mac.Tests;

// Real hooks.json, Unix sockets, recovery and reminder files. Only the CLI is
// synthetic. Each test uses an independent short home within the temp folder.
public sealed class MacActivityControllerTests : IDisposable
{
    private const string Executable = "/Applications/StellaTide.app/Contents/MacOS/StellaTide";
    private const string ThreadId = "19ce48c7-951c-4223-aeab-a67f32fb5211";
    private const string TurnId = "6d42ded9-5099-4801-9793-3f0800962232";
    private readonly DirectoryInfo _root = Directory.CreateDirectory(Path.Combine(
        OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), $"st-{Guid.NewGuid():N}"[..16]));
    private readonly List<string?> _clients = [];
    private int _disposedClients;
    private volatile bool _trusted;
    private volatile bool _read;
    private volatile string _turn = "inProgress";
    private bool _badSocket;
    private MacActivityPaths Paths => MacActivityPaths.Resolve(_root.FullName, null);
    private string Hooks => Path.Combine(Paths.CodexHome, "hooks.json");
    private string Reminders => Path.Combine(Paths.Directory, "activity-reminders.json");

    private MacActivityController Controller(Action<bool>? save = null, TimeSpan? trustRetryDelay = null) => new(cli =>
    {
        _clients.Add(cli);
        var paths = Paths;
        if (_badSocket) paths = paths with { Directory = Path.Combine(paths.Directory, new string('x', 104)) };
        return MacActivityRuntime.Create(paths, Executable, new Session(Reply, () => _disposedClients++));
    }, save, trustRetryDelay);

    private JsonElement Reply(string method)
    {
        if (method == "hooks/list")
        {
            string[] events = ["userPromptSubmit", "stop", "interrupt", "sessionEnd", "permissionRequest"];
            var hooks = events.Select(name => new
            {
                eventName = name, source = "user", sourcePath = Hooks, handlerType = "command", timeoutSec = 3,
                command = $"'{Executable}' " + (name == "permissionRequest" ? "--activity-permission" : "--activity-hook"),
                enabled = true, trustStatus = _trusted || name != "permissionRequest" ? "trusted" : "untrusted"
            });
            return JsonSerializer.SerializeToElement(new { data = new[] { new { hooks } } });
        }
        if (method == "thread/turns/list")
        {
            string status = _turn;
            long? completedAt = status == "inProgress" ? null : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return JsonSerializer.SerializeToElement(new { data = new[] { new { id = TurnId, status, completedAt } } });
        }
        Assert.Equal("thread/list", method);
        return JsonSerializer.SerializeToElement(new
        {
            data = new[] { new { id = ThreadId, name = "Synthetic session", preview = "private prompt" } },
            readStates = new Dictionary<string, object>
            {
                [ThreadId] = new { revision = "r1", firstUnread = _read ? null : new { type = "turn", turnId = TurnId } }
            }
        });
    }

    private async Task HookAsync(string name)
    {
        using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
        {
            session_id = ThreadId, turn_id = TurnId, hook_event_name = name, prompt = "private prompt"
        }));
        using var output = new MemoryStream();
        bool permission = name == "PermissionRequest";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await MacActivitySignals.ReportAsync(Paths.Directory, permission, input, output, deadline.Token);
        deadline.Token.ThrowIfCancellationRequested();
        Assert.Equal(permission ? "" : "{\"continue\":true}\n", Encoding.UTF8.GetString(output.ToArray()));
    }

    private static async Task WaitForAsync(MacActivityController controller, Func<MacActivityState, bool> predicate)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check() { if (predicate(controller.State)) done.TrySetResult(); }
        controller.Changed += Check;
        try
        {
            Check();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(8));
        }
        finally { controller.Changed -= Check; }
    }

    private static Task WaitForAsync(MacActivityController controller, CodexTurnStatus status) =>
        WaitForAsync(controller, state => state.Sessions is [{ Status: var value }] && status == value);

    private async Task InstallAsync(MacActivityController controller)
    {
        Directory.CreateDirectory(Paths.CodexHome);
        await controller.PreviewAsync(ActivityHookChangeKind.Install);
        Assert.False(File.Exists(Hooks));
        var preview = Assert.IsType<ActivityHookChangePreview>(controller.State.Preview);
        await controller.ApplyAsync(preview);
        Assert.True(controller.State.Enabled);
        Assert.True(File.Exists(Hooks));
    }

    [Fact]
    public async Task CatalogOwnsTheListenerIndependentlyOfHomeModulesAndRechecksTrust()
    {
        var preferences = new List<bool>();
        var controller = Controller(preferences.Add);
        await using var plugins = new MacPanelPlugins(7, _ => Assert.Fail("Unexpected home change"),
            _ => Assert.Fail(), controller);
        var catalog = plugins.Catalog;
        await catalog.StartSessionActivityAsync(false);
        Assert.Empty(_clients);
        Assert.Same(controller, catalog.SessionActivity);
        _trusted = true;
        await InstallAsync(controller);
        await HookAsync("UserPromptSubmit");
        await WaitForAsync(controller, CodexTurnStatus.Running);
        _turn = "completed";
        await HookAsync("Stop");
        await WaitForAsync(controller, CodexTurnStatus.Completed);
        await catalog.SessionActivity!.SetEnabledAsync(false);
        Assert.Null(controller.State.Titles);
        Assert.Empty(controller.State.Sessions);
        Assert.True(File.Exists(Hooks));
        Assert.Contains(TurnId, File.ReadAllText(Reminders));
        _trusted = false;
        int previous = _disposedClients;
        await controller.RefreshAsync();
        Assert.Equal(previous + 1, _disposedClients);
        await catalog.SessionActivity.SetEnabledAsync(true);
        Assert.Null(controller.State.Titles);
        Assert.Equal(ActivityHookSetupState.ApprovalRequired, controller.State.Status?.State);
        Assert.Empty(controller.State.Sessions);
        _trusted = true;
        await controller.RefreshAsync();
        await WaitForAsync(controller, CodexTurnStatus.Completed);
        Assert.Equal([true, false, true], preferences);
        Assert.Equal(7, catalog.Selection.DisabledMask);
    }

    [Fact]
    public async Task NoMonitoringUntilOptInAndAllFiveAreTrustedAndStopsOnRevocation()
    {
        await using var activity = Controller();
        Assert.False(activity.State.Enabled);
        Assert.Empty(_clients);
        Assert.Empty(_root.EnumerateFileSystemInfos());
        await InstallAsync(activity);
        Assert.Equal(ActivityHookSetupState.ApprovalRequired, activity.State.Status?.State);
        await HookAsync("UserPromptSubmit");
        Assert.False(Directory.Exists(Paths.Directory));
        Assert.Empty(activity.State.Sessions);
        _trusted = true;
        await activity.RefreshAsync();
        Assert.NotNull(activity.State.Titles);
        await HookAsync("UserPromptSubmit");
        await WaitForAsync(activity, CodexTurnStatus.Running);
        await HookAsync("PermissionRequest");
        await WaitForAsync(activity, CodexTurnStatus.WaitingForApproval);
        _trusted = false;
        File.WriteAllText(Path.Combine(Paths.CodexHome, "config.toml"), "# changed\n");
        await WaitForAsync(activity, state => state.Status?.State == ActivityHookSetupState.ApprovalRequired);
        Assert.Null(activity.State.Titles);
        Assert.Empty(activity.State.Sessions);
        Assert.False(File.Exists(Reminders));
    }

    [Theory]
    [InlineData("completed", CodexTurnStatus.Completed)]
    [InlineData("failed", CodexTurnStatus.Failed)]
    public async Task RealSocketResultIsRecheckedOnRestartAndExcludedAfterReading(string result, CodexTurnStatus expected)
    {
        _trusted = true;
        await using (var first = Controller())
        {
            await InstallAsync(first);
            await HookAsync("UserPromptSubmit");
            await WaitForAsync(first, CodexTurnStatus.Running);
            _turn = result;
            await HookAsync("Stop");
            await WaitForAsync(first, expected);
        }
        var saved = File.ReadAllText(Reminders);
        Assert.Contains(TurnId, saved);
        Assert.DoesNotContain("private", saved);
        Assert.DoesNotContain("Synthetic", saved);
        await using var second = Controller();
        await second.RefreshAsync();
        Assert.False(second.State.Enabled);
        Assert.Null(second.State.Titles);
        Assert.Empty(second.State.Sessions);
        await second.SetEnabledAsync(true);
        await WaitForAsync(second, expected);
        _read = true;
        await WaitForAsync(second, state => state.Sessions.Count == 0);
        await second.SetEnabledAsync(false);
        Assert.DoesNotContain(TurnId, File.ReadAllText(Reminders));
        Assert.True(File.Exists(Hooks));
        Assert.Null(second.State.Titles);
    }

    [Fact]
    public async Task ClosingTheQuotaPanelDoesNotPostponeAutomaticTrustChecks()
    {
        await using var controller = Controller(trustRetryDelay: TimeSpan.FromMilliseconds(250));
        await InstallAsync(controller);
        Assert.Equal(ActivityHookSetupState.ApprovalRequired, controller.State.Status?.State);
        _trusted = true;
        var monitoring = WaitForAsync(controller, state => state.Titles != null);
        // Closing the popover cancels any outstanding preview, including when
        // the user only opened the quota panel to look for the new dots.
        while (!monitoring.IsCompleted)
        {
            controller.CancelPreview();
            await Task.Delay(25);
        }
        await monitoring;
        Assert.Equal(ActivityHookSetupState.Active, controller.State.Status?.State);
    }

    [Fact]
    public async Task PreviewIsCancelledOnCloseAndDoesNotAuthorizeAnUnseenEdit()
    {
        await using var controller = Controller();
        Directory.CreateDirectory(Paths.CodexHome);
        await controller.PreviewAsync(ActivityHookChangeKind.Install);
        var preview = Assert.IsType<ActivityHookChangePreview>(controller.State.Preview);
        controller.CancelPreview();
        await controller.ApplyAsync(preview);
        Assert.False(File.Exists(Hooks));
        await controller.PreviewAsync(ActivityHookChangeKind.Install);
        File.WriteAllText(Hooks, """{"hooks":{},"private":"do not change"}""");
        await controller.ApplyAsync(controller.State.Preview!);
        Assert.Equal(ActivityIssue.Change, controller.State.Issue);
        Assert.Contains("do not change", File.ReadAllText(Hooks));
        Assert.False(controller.State.Enabled);
        Assert.Null(controller.State.Preview);
    }

    [Fact]
    public async Task FailedListenerCanRecoverAndChangingCliRechecksTrustBeforeReopening()
    {
        _badSocket = true;
        _trusted = true;
        await using var controller = Controller();
        await InstallAsync(controller);
        Assert.Equal(ActivityIssue.Listener, controller.State.Issue);
        Assert.Null(controller.State.Titles);
        _badSocket = false;
        await controller.RefreshAsync();
        Assert.NotNull(controller.State.Titles);
        await HookAsync("UserPromptSubmit");
        await WaitForAsync(controller, CodexTurnStatus.Running);
        _trusted = false;
        await controller.SelectExecutableAsync("other");
        Assert.Equal("other", _clients.Last());
        Assert.Empty(controller.State.Sessions);
        Assert.Null(controller.State.Titles);
        Assert.Equal(ActivityHookSetupState.ApprovalRequired, controller.State.Status?.State);
        await controller.PreviewAsync(ActivityHookChangeKind.Uninstall);
        await controller.ApplyAsync(controller.State.Preview!);
        Assert.False(controller.State.Enabled);
        Assert.Equal(ActivityHookSetupState.NotInstalled, controller.State.Status?.State);
        Assert.DoesNotContain(Executable, File.ReadAllText(Hooks));
    }

    [Fact]
    public async Task RestoreDoesNotWriteAndDisablingIsRememberedEvenIfTheAppQuitsImmediately()
    {
        var changes = new List<bool>();
        _trusted = true;
        await using (var first = Controller(changes.Add))
        {
            await first.PreviewAsync(ActivityHookChangeKind.Install);
            first.CancelPreview();
            Assert.Empty(changes);
            await InstallAsync(first);
            Assert.True(Assert.Single(changes));
        }
        await using var next = Controller(changes.Add);
        await next.SetEnabledAsync(true, remember: false);
        Assert.NotNull(next.State.Titles);
        Assert.Single(changes);
        var disabling = next.SetEnabledAsync(false);
        Assert.Equal([true, false], changes);
        await next.DisposeAsync();
        await disabling;
        Assert.False(next.State.Enabled);
        Assert.True(File.Exists(Hooks));
    }

    [Fact]
    public async Task TwoIdRolloutRecoversAnUnansweredQuestionWithoutAStartHookAndDropsItOnRemoval()
    {
        _trusted = true;
        await using var controller = Controller();
        await InstallAsync(controller);
        var sessions = Directory.CreateDirectory(Path.Combine(Paths.CodexHome, "sessions"));
        var log = Path.Combine(sessions.FullName, $"rollout-2030-02-01T00-00-00-{ThreadId}_{Guid.NewGuid():D}.jsonl");
        var time = DateTime.UtcNow;
        File.WriteAllText(log, string.Join('\n',
            JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = ThreadId, source = "cli" } }),
            JsonSerializer.Serialize(new { timestamp = time, type = "event_msg", payload = new { type = "task_started", turn_id = TurnId } }),
            JsonSerializer.Serialize(new { timestamp = time.AddTicks(1), type = "response_item", payload = new
                { type = "function_call", name = "request_user_input", call_id = "synthetic", arguments = "private" } })) + "\n");
        await WaitForAsync(controller, CodexTurnStatus.WaitingForAnswer);
        Assert.Equal(ThreadId, Assert.Single(controller.State.Sessions).SessionId);
        File.AppendAllText(log, JsonSerializer.Serialize(new { timestamp = DateTime.UtcNow, type = "response_item",
            payload = new { type = "function_call_output", call_id = "synthetic", output = "private" } }) + "\n");
        await WaitForAsync(controller, CodexTurnStatus.Running);
        File.Delete(Hooks);
        await WaitForAsync(controller, state => state.Status?.State == ActivityHookSetupState.NotInstalled);
        Assert.Null(controller.State.Titles);
        Assert.Empty(controller.State.Sessions);
        Assert.False(File.Exists(Reminders));
    }

    [Fact]
    public void SocketAndReminderDirectoriesAreScopedToAnAbsoluteProfile()
    {
        Assert.Equal(Paths, MacActivityPaths.Resolve(_root.FullName, Paths.CodexHome + Path.DirectorySeparatorChar));
        var other = MacActivityPaths.Resolve(_root.FullName, Path.Combine(_root.FullName, "other"));
        Assert.NotEqual(Paths.Directory, other.Directory);
        Assert.DoesNotContain("other", Path.GetFileName(other.Directory));
        Assert.Throws<IOException>(() => MacActivityPaths.Resolve("relative", null));
        Assert.Throws<IOException>(() => MacActivityPaths.Resolve(_root.FullName, "relative"));
    }

    private sealed class Session(Func<string, JsonElement> reply, Action dispose) : ICodexAppServerSession
    {
        private int _disposed;
        public event EventHandler<string>? NotificationReceived { add { } remove { } }
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }
        public Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken cancellationToken)
            => Task.FromResult(reply(method));
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) dispose();
            return ValueTask.CompletedTask;
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
