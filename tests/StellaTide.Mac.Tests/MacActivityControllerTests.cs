using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;
using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Views;
using StellaTide.Tests;

namespace StellaTide.Mac.Tests;

// Real hooks.json, Unix sockets, recovery and reminder files. Only the CLI is
// synthetic. Each test uses an independent short home within the temp folder.
public sealed class MacActivityControllerTests : IDisposable
{
    private const string Executable = "/Applications/StellaTide.app/Contents/MacOS/StellaTide";
    private const string ThreadId = "19ce48c7-951c-4223-aeab-a67f32fb5211";
    private const string TurnId = "6d42ded9-5099-4801-9793-3f0800962232";
    private readonly DirectoryInfo _root = Directory.CreateDirectory(MacActivityTestPaths.NewDirectory());
    private readonly List<string?> _clients = [];
    private int _disposedClients;
    private volatile bool _trusted;
    private volatile bool _read;
    private volatile string _turn = "inProgress";
    private bool _badSocket;
    private bool _failRuntime;
    private MacActivityPaths Paths => MacActivityTestPaths.Profile(_root.FullName);
    private string Hooks => Path.Combine(Paths.CodexHome, "hooks.json");
    private string Reminders => Path.Combine(Paths.Directory, "activity-reminders.json");

    private MacActivityController Controller(Action<bool>? save = null, TimeProvider? retryClock = null,
        Func<string, JsonElement>? reply = null) => new(cli =>
    {
        if (_failRuntime) throw new IOException("Synthetic runtime failure.");
        _clients.Add(cli);
        var paths = Paths;
        if (_badSocket) paths = paths with { Directory = Path.Combine(paths.Directory, new string('x', 104)) };
        return MacActivityRuntime.Create(paths, Executable, new Session(reply ?? Reply, () => _disposedClients++));
    }, save, retryClock);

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
        // As in MacActivitySignalsTests, let the writer close first on Windows.
        // A pending Unix socket read there can otherwise miss the frame's EOF.
        using var lead = OperatingSystem.IsWindows() && Directory.Exists(Paths.Directory)
            ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) : null;
        if (lead != null)
            await lead.ConnectAsync(new UnixDomainSocketEndPoint(Path.Combine(Paths.Directory, "a.sock")), deadline.Token);
        await MacActivitySignals.ReportAsync(Paths.Directory, permission, input, output, deadline.Token);
        lead?.Shutdown(SocketShutdown.Send);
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
        var clock = new ResetTestClock();
        await using var controller = Controller(retryClock: clock);
        await InstallAsync(controller);
        Assert.Equal(ActivityHookSetupState.ApprovalRequired, controller.State.Status?.State);
        _trusted = true;
        // Closing the popover cancels any outstanding preview, including when
        // the user only opened the quota panel to look for the new dots.
        clock.Advance(14);
        controller.CancelPreview();
        Assert.Equal(clock.GetUtcNow().AddSeconds(1), clock.Due);
        clock.Advance(1);
        await WaitForAsync(controller, state => !state.Busy && state.Titles != null);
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
    public async Task CancelledTrustCheckKeepsTheInstalledHooksAvailableForReviewedRemoval()
    {
        var changes = new List<bool>();
        await using var controller = Controller(changes.Add, reply: _ => throw new OperationCanceledException());
        await controller.RefreshAsync();
        Assert.Equal(ActivityHookSetupState.NotInstalled, controller.State.Status?.State);
        await InstallAsync(controller);
        Assert.Equal(ActivityIssue.Setup, controller.State.Issue);
        Assert.Equal(ActivityHookSetupState.InstalledStatusUnavailable, controller.State.Status?.State);
        Assert.True(controller.State.Status?.HasInstalledHandlers);
        Assert.Null(controller.State.Titles);
        Assert.False(Directory.Exists(Paths.Directory));
        var page = ActivitySetupPanel.Build(controller.State);
        Assert.True(PanelLayoutChecks.Button(page, Command.PreviewRemoval).Enabled);
        Assert.True(PanelLayoutChecks.Button(page, Command.CheckActivity).Enabled);
        Assert.DoesNotContain(page.Parts.OfType<Control>(), control => control.Action == Command.PreviewHooks);
        await controller.PreviewAsync(ActivityHookChangeKind.Uninstall);
        var stale = Assert.IsType<ActivityHookChangePreview>(controller.State.Preview);
        File.AppendAllText(Hooks, "\n");
        await controller.ApplyAsync(stale);
        Assert.Equal(ActivityIssue.Change, controller.State.Issue);
        Assert.Contains(Executable, File.ReadAllText(Hooks));
        Assert.True(Assert.Single(changes));

        await controller.PreviewAsync(ActivityHookChangeKind.Uninstall);
        await controller.ApplyAsync(controller.State.Preview!);
        Assert.False(controller.State.Enabled);
        Assert.Equal(ActivityHookSetupState.NotInstalled, controller.State.Status?.State);
        Assert.DoesNotContain(Executable, File.ReadAllText(Hooks));
        Assert.Equal([true, false], changes);
    }

    [Fact]
    public async Task SuccessfulRemovalSurvivesFailureToReopenTheRuntimeForVerification()
    {
        _trusted = true;
        await using var controller = Controller(enabled => _failRuntime = !enabled);
        await InstallAsync(controller);
        Assert.NotNull(controller.State.Titles);
        await controller.PreviewAsync(ActivityHookChangeKind.Uninstall);
        await controller.ApplyAsync(controller.State.Preview!);
        Assert.DoesNotContain(Executable, File.ReadAllText(Hooks));
        Assert.False(controller.State.Enabled);
        Assert.Null(controller.State.Titles);
        Assert.Equal(ActivityIssue.Setup, controller.State.Issue);
        Assert.Equal(ActivityHookSetupState.NotInstalled, controller.State.Status?.State);
        var page = ActivitySetupPanel.Build(controller.State);
        Assert.DoesNotContain(page.Parts.OfType<Control>(), control => control.Action == Command.PreviewRemoval);
        Assert.True(PanelLayoutChecks.Button(page, Command.CheckActivity).Enabled);
        _failRuntime = false;
        await controller.RefreshAsync();
        Assert.Equal(ActivityIssue.None, controller.State.Issue);
        Assert.Equal(ActivityHookSetupState.NotInstalled, controller.State.Status?.State);
    }

    [Fact]
    public async Task OnlyAFreshTrustCheckAfterTimeoutCanOpenTheListener()
    {
        var clock = new ResetTestClock();
        bool stuck = true;
        _trusted = true;
        await using var controller = Controller(retryClock: clock,
            reply: method => stuck ? throw new OperationCanceledException() : Reply(method));
        await InstallAsync(controller);
        Assert.Equal(clock.GetUtcNow().AddSeconds(15), clock.Due);
        Assert.Null(controller.State.Titles);
        stuck = false;
        clock.Advance(15);
        await WaitForAsync(controller, state => !state.Busy && state.Titles != null);
        Assert.Null(controller.State.PendingCheck);
        Assert.Equal(ActivityIssue.None, controller.State.Issue);
        Assert.Null(clock.Due);
    }

    [Fact]
    public async Task ConfigurationChangedDuringTrustCheckCannotStartMonitoring()
    {
        _trusted = true;
        var config = Path.Combine(Paths.CodexHome, "config.toml");
        await using var controller = Controller(reply: method =>
        {
            File.WriteAllText(config, "[features]\nhooks = false\n");
            return Reply(method);
        });
        await InstallAsync(controller);
        Assert.Null(controller.State.Titles);
        Assert.False(Directory.Exists(Paths.Directory));
        await controller.RefreshAsync();
        Assert.Equal(ActivityHookSetupState.HooksDisabled, controller.State.Status?.State);
        Assert.True(PanelLayoutChecks.Button(ActivitySetupPanel.Build(controller.State), Command.PreviewRemoval).Enabled);
    }

    [Fact]
    public async Task UnreadableConfigurationAfterInstallRequiresANewReviewBeforeRemoval()
    {
        var config = Path.Combine(Paths.CodexHome, "config.toml");
        await using var controller = Controller(enabled =>
        {
            if (enabled) File.WriteAllBytes(config, [0xff]);
        });
        await InstallAsync(controller);
        Assert.Null(controller.State.Titles);
        Assert.Equal(ActivityHookSetupState.Error, controller.State.Status?.State);
        Assert.True(PanelLayoutChecks.Button(ActivitySetupPanel.Build(controller.State), Command.PreviewRemoval).Enabled);
        await controller.PreviewAsync(ActivityHookChangeKind.Uninstall);
        Assert.Null(controller.State.Preview);
        Assert.Contains(Executable, File.ReadAllText(Hooks));
        File.WriteAllText(config, "# readable");
        await controller.PreviewAsync(ActivityHookChangeKind.Uninstall);
        await controller.ApplyAsync(controller.State.Preview!);
        Assert.Equal(ActivityHookSetupState.NotInstalled, controller.State.Status?.State);
        Assert.Equal("# readable", File.ReadAllText(config));
    }

    [Fact]
    public async Task ADelayedTrustReplyCannotOpenTheListenerAfterAnotherCliWasSelected()
    {
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _trusted = true;
        await using var controller = Controller(reply: method =>
        {
            var result = Reply(method);
            if (method == "hooks/list" && started.TrySetResult())
                Assert.True(release.Wait(TimeSpan.FromSeconds(8)));
            return result;
        });
        var published = false;
        controller.Changed += () => published |= controller.State.Titles != null;
        var installing = InstallAsync(controller);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(8));
        _trusted = false;
        var switching = controller.SelectExecutableAsync(() => (true, "other"));
        release.Set();
        await Task.WhenAll(installing, switching);
        Assert.False(published);
        Assert.False(Directory.Exists(Paths.Directory));
        Assert.Equal(ActivityHookSetupState.ApprovalRequired, controller.State.Status?.State);
    }

    [Fact]
    public async Task FailedListenerCanRecoverAndChangingCliRechecksTrustBeforeReopening()
    {
        var clock = new ResetTestClock();
        _badSocket = true;
        _trusted = true;
        await using var controller = Controller(retryClock: clock);
        await InstallAsync(controller);
        Assert.Equal(ActivityIssue.Listener, controller.State.Issue);
        Assert.True(controller.State.SocketPathTooLong);
        Assert.Null(controller.State.Titles);
        Assert.Null(clock.Due);
        clock.Advance(600);
        clock.FireQueuedCallback();
        Assert.False(controller.State.Busy);
        _badSocket = false;
        await controller.RefreshAsync();
        Assert.False(controller.State.SocketPathTooLong);
        Assert.NotNull(controller.State.Titles);
        await HookAsync("UserPromptSubmit");
        await WaitForAsync(controller, CodexTurnStatus.Running);
        _trusted = false;
        await controller.SelectExecutableAsync(() => (true, "other"));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListenerHandoffRetriesQuicklyAndBacksOffOnlyIfTheSocketStaysBusy(bool staysBusy)
    {
        _trusted = true;
        var clock = new ResetTestClock();
        await using var owner = new MacActivitySignals(Paths.Directory);
        await owner.StartAsync();
        await using var controller = Controller(retryClock: clock);
        await InstallAsync(controller);
        if (!staysBusy)
        {
            await owner.DisposeAsync();
            clock.Advance(3);
            await WaitForAsync(controller, state => !state.Busy && state.Titles != null);
            Assert.Null(clock.Due);
            return;
        }
        foreach (int seconds in new[] { 3, 6, 12, 24, 48, 60, 60 })
        {
            Assert.Equal(ActivityIssue.Listener, controller.State.Issue);
            Assert.Equal(clock.GetUtcNow().AddSeconds(seconds), clock.Due);
            int previous = _clients.Count;
            clock.Advance(seconds);
            await WaitForAsync(controller, state => !state.Busy);
            Assert.Equal(previous + 1, _clients.Count);
        }
        await controller.SelectExecutableAsync(() => (true, "other"));
        Assert.Equal(clock.GetUtcNow().AddSeconds(3), clock.Due);
        await controller.PreviewAsync(ActivityHookChangeKind.Uninstall);
        Assert.Null(clock.Due);
        controller.CancelPreview();
        Assert.Equal(ActivityIssue.Listener, controller.State.Issue);
        Assert.Equal(clock.GetUtcNow().AddSeconds(3), clock.Due);
        await owner.DisposeAsync();
        await controller.RefreshAsync();
        Assert.Null(clock.Due);
        Assert.NotNull(controller.State.Titles);
        await HookAsync("UserPromptSubmit");
        await WaitForAsync(controller, CodexTurnStatus.Running);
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
        var paths = MacActivityPaths.Resolve(_root.FullName, null);
        Assert.Equal(paths, MacActivityPaths.Resolve(_root.FullName, paths.CodexHome + Path.DirectorySeparatorChar));
        var other = MacActivityPaths.Resolve(_root.FullName, Path.Combine(_root.FullName, "other"));
        Assert.NotEqual(paths.Directory, other.Directory);
        Assert.DoesNotContain("other", Path.GetFileName(other.Directory));
        Assert.Throws<IOException>(() => MacActivityPaths.Resolve("relative", null));
        Assert.Throws<IOException>(() => MacActivityPaths.Resolve(_root.FullName, "relative"));
    }

    [Fact]
    public void SocketPathLimitCountsUtf8BytesIncludingTheFilename()
    {
        MacActivityTestPaths.CheckSocketPath(Path.Combine(_root.FullName, "星"));
        int padding = 103 - Encoding.UTF8.GetByteCount(Path.Combine(_root.FullName, "星", "a.sock"));
        var directory = Path.Combine(_root.FullName, "星" + new string('x', padding));
        MacActivitySignals.EnsurePrivateDirectory(directory);
        Assert.Throws<PathTooLongException>(() => MacActivitySignals.EnsurePrivateDirectory(directory + "x"));
        Assert.False(Directory.Exists(directory + "x"));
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
