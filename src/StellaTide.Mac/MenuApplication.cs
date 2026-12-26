using System.Runtime.InteropServices;
using StellaTide.Application;
using StellaTide.Application.Updates;
using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Mac.Views;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac;

// AppKit owns the UI thread. UsageMonitor serializes background reads and raises
// its state events under one lock. Publish an immutable reading to the next UI tick.
internal sealed partial class MenuApplication : IDisposable
{
    private enum Page { Home, Settings, Activity, Plugins, Usage, Credits }

    private const string ModeKey = "MenuDisplayMode";
    private const string DisabledPluginsKey = "DisabledPlugins";
    private const string DisableUpdateCheckKey = "DisableUpdateCheckOnLaunch";
    private const string UpdateChannelKey = "GitHubUpdateChannel";
    private const string ActivityKey = "MonitorCodexSessions";
    private readonly MacUsageProvider _provider = new();
    private readonly UsageMonitor _monitor;
    private readonly MacResetHost _resets;
    private readonly MacActivityController _activity = new(saveEnabled: SaveActivityPreference);
    private readonly MacSessionList _sessions;
    private readonly MacPanelPlugins _plugins;
    private readonly MacUpdater _updates;
    private readonly nint _framework = NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
    private volatile Reading _reading = new();
    private volatile bool _stopping;
    private int _queued;
    private nint _application;
    private nint _target;
    private nint _workspaceEvents;
    private nint _clockEvents;
    private nint _item;
    private nint _button;
    private nint _tick;
    private NativePanel? _panel;
    private MenuActivityIcon? _activityIcon;
    private MenuMode _mode;
    private volatile Page _page;
    private CreditPages? _creditPages;
    private bool _showing;
    private bool _fastClock;
    private bool _manual;
    private bool _checkOnLaunch;
    private bool _cleanTermination;
    private bool _fatal;
    private ChannelAction? _tokenDialog;
    private Guid? _relaunch;

    internal MenuApplication(Guid? relaunch = null)
    {
        _relaunch = relaunch;
        var pool = New("NSAutoreleasePool");
        try
        {
            _plugins = new(Get(Defaults, "integerForKey:", Str(DisabledPluginsKey)),
                selection => SavePreference(DisabledPluginsKey, selection.DisabledMask),
                _ => Console.Error.WriteLine("StellaTide · MAC_PLUGIN_FAILED"));
            var choice = (int)Get(Defaults, "integerForKey:", Str(UpdateChannelKey));
            _updates = new(new MacGitHubUpdates(), DownloadDestination.DownloadsFolder, InstallUpdateAsync,
                new MacUpdatePreferences(new MacUpdateKeychain(), choice, value => SavePreference(UpdateChannelKey, value)));
        }
        finally { Send(pool, "drain"); }
        _sessions = new MacSessionList(QueueRender);
        _activity.Changed += QueueRender;
        // Allow the probe's individual version, handshake and quota deadlines to
        // produce a useful diagnostic before the monitor's outer cancellation.
        _monitor = new UsageMonitor(_provider, requestTimeout: TimeSpan.FromSeconds(40));
        _resets = new(_monitor, QueueRender);
        _monitor.RefreshStarted += () => Publish(_reading with { Refreshing = true });
        _monitor.AccountChanged += () => Publish(new Reading());
        _monitor.SnapshotUpdated += snapshot => Publish(_reading.Success(snapshot, _provider.LastReport));
        _monitor.RefreshFailed += error => Publish(_reading.Failure(_provider.LastReport, error));
        _updates.Changed += () =>
        {
            if (_page == Page.Settings || _updates.State.Stage != UpdateStage.Downloading) QueueRender();
        };
    }

    internal void Run()
    {
        var pool = New("NSAutoreleasePool");
        try
        {
            _application = Get(Class("NSApplication"), "sharedApplication");
            Flag(_application, "setActivationPolicy:", 1); // NSApplicationActivationPolicyAccessory
            var cls = NativeClass.Create("STMenuDelegate", "NSObject", Register);
            // NSApplication.delegate and NSControl.target are weak. Own this
            // object for the process lifetime, including outstanding main-thread posts.
            _target = Get(cls, "new");
            Send(_application, "setDelegate:", _target);
            Send(_application, "run");
        }
        finally
        {
            Dispose();
            Send(pool, "drain");
        }
    }

    private void Register(nint cls)
    {
        void Bind(string name, Action<nint> callback) =>
            NativeClass.Bind<NativeClass.ActionMethod>(cls, name, (_, _, sender) =>
            {
                if (_stopping) return;
                try
                {
                    callback(sender);
                }
                catch (Exception)
                {
                    // An exception cannot cross the Objective-C callback boundary.
                    FatalError();
                }
            }, "v@:@");

        Bind("applicationDidFinishLaunching:", _ => Launch());
        Bind("applicationWillTerminate:", _ =>
        {
            _cleanTermination = !_fatal;
            Dispose();
        });
        Bind("togglePanel:", _ => Toggle());
        Bind("performAction:", sender =>
        {
            var action = (Command)(int)Get(sender, "tag");
            if (action is Command.UseReset or Command.ToggleAutoReset) HandleReset(sender);
            else Perform(action);
        });
        Bind("togglePlugin:", sender =>
        {
            if (_page != Page.Plugins || _relaunch != null || _updates.State.HandingOff) return;
            _plugins.SetEnabled((int)Get(sender, "tag"), Get(sender, "state") == 1);
            Render();
        });
        Bind("selectChannel:", SelectChannel);
        Bind("editToken:", _ => EditToken());
        Bind("confirmReset:", _ => ConfirmReset());
        Bind("resetInvalidated:", _ => ResetAccountWarning(revoking: false));
        Bind("resetRevocationFailed:", _ => ResetAccountWarning(revoking: true));
        Bind("clockChanged:", _ => _resets.Current?.Recheck());
        Bind("wake:", sender =>
        {
            if (_relaunch != null) return;
            _resets.Current?.Recheck();
            _ = _monitor.RefreshAsync();
            if (_activity.State is { Enabled: true, Busy: false, Preview: null }) _ = _activity.RefreshAsync();
        });
        Bind("confirmRelaunch:", sender =>
        {
            if (_relaunch is { } id) _ = ConfirmLaunchAsync(id);
        });
        Bind("acceptRelaunch:", _ => StartMonitoring());
        Bind("rejectRelaunch:", _ => Send(_application, "terminate:", 0));
        Bind("refreshView:", _ =>
        {
            Interlocked.Exchange(ref _queued, 0);
            if (_resets.TakeGrantWarning())
                Dialogs.Alert(Text("自动用卡授权未保存", "Automatic reset permission not saved"),
                    Text("请检查本机目录权限，更新后为需要的账号重新开启自动用卡。",
                        "Check folder permissions. After updating, re-enable automatic resets for the affected accounts."),
                    Text("好", "OK"));
            if (_updates.State.Stage == UpdateStage.Installed) Send(_application, "terminate:", 0);
            else Render();
        });
        Bind("tick:", _ =>
        {
            if (_page is Page.Home or Page.Credits or Page.Usage && _panel?.IsVisible == true) Render();
        });
        // A status item behind the camera housing may have a window even
        // though AppKit declines to show a popover. Don't run a hidden clock.
        Bind("popoverDidShow:", sender =>
        {
            StopTick();
            if (_panel?.IsVisible == true)
            {
                _showing = true;
                Render();
            }
        });
        Bind("popoverDidClose:", _ =>
        {
            _showing = false;
            _page = Page.Home;
            _creditPages = null;
            _activity.CancelPreview();
            _sessions.Hide();
            _panel?.Clear();
            StopTick();
            if (_tokenDialog != null) OnMainThread(_target, "editToken:");
            if (_resetDialog != null) OnMainThread(_target, "confirmReset:");
        });
        NativeClass.Bind<NativeClass.ReopenMethod>(cls, "applicationShouldHandleReopen:hasVisibleWindows:",
            (_, _, _, _) =>
            {
                try
                {
                    if (!_stopping && _panel != null && _relaunch == null && !_updates.State.HandingOff) Reopen();
                }
                catch (Exception)
                {
                    FatalError();
                }
                return 0;
            }, "B@:@B");
    }

    private void Launch()
    {
        var bar = Get(Class("NSStatusBar"), "systemStatusBar");
        _item = Get(StatusItem(bar), "retain");
        // The previous process still owns the visible menu item until it accepts us.
        if (_relaunch != null) Set(_item, "setVisible:", false);
        _button = Get(_item, "button");
        if (_button == 0) throw new InvalidOperationException("Status button unavailable.");
        _activityIcon = new MenuActivityIcon(_button);
        Send(_button, "setTarget:", _target);
        Send(_button, "setAction:", Sel("togglePanel:"));
        var saved = (int)Get(Defaults, "integerForKey:", Str(ModeKey));
        _mode = Enum.IsDefined((MenuMode)saved) ? (MenuMode)saved : MenuMode.FiveHours;
        _checkOnLaunch = Get(Defaults, "integerForKey:", Str(DisableUpdateCheckKey)) == 0;
        _panel = new NativePanel(_target, _button);
        _workspaceEvents = Get(Get(Class("NSWorkspace"), "sharedWorkspace"), "notificationCenter");
        ObserveWake(_workspaceEvents, _target, _framework);
        _clockEvents = Get(Class("NSNotificationCenter"), "defaultCenter");
        ObserveClock(_clockEvents, _target);
        Render();
        // A successful launch request is not enough. Wait for the new status
        // item and a live AppKit event loop before the previous process leaves.
        if (_relaunch != null) ScheduleRelaunchCheck(_target);
        else StartMonitoring();
    }

    private async Task ConfirmLaunchAsync(Guid id)
    {
        try
        {
            await MacRelaunch.ConfirmAsync(id, Environment.ProcessPath!, Program.VersionNumber,
                CancellationToken.None).ConfigureAwait(false);
            if (!_stopping) OnMainThread(_target, "acceptRelaunch:");
        }
        catch (Exception)
        {
            if (!_stopping) OnMainThread(_target, "rejectRelaunch:");
        }
    }

    private void StartMonitoring()
    {
        if (_relaunch != null) Set(_item, "setVisible:", true);
        _relaunch = null;
        _resets.Start();
        // The local index belongs to this process and Codex home. Serialized
        // subscriptions can reuse it when the quota account changes.
        var local = new MacLocalTokenUsageSource();
        _plugins.StartTokens(allowAccount => new TokenActivityMonitor(
            allowAccount ? _provider.CreateAccountTokenSource : null, local.ReadRecent), QueueRender);
        _ = _monitor.StartAsync();
        if (Get(Defaults, "integerForKey:", Str(ActivityKey)) == 1)
            _ = _activity.SetEnabledAsync(true, remember: false);
        if (_checkOnLaunch) _ = _updates.CheckAsync(atLaunch: true);
    }

    private static nint Defaults => Get(Class("NSUserDefaults"), "standardUserDefaults");

    private static void SaveActivityPreference(bool enabled) => SavePreference(ActivityKey, enabled ? 1 : 0);

    private static void SavePreference(string key, int value)
    {
        // Confirmed hook and keychain edits finish on worker threads with no
        // AppKit run-loop autorelease pool. NSUserDefaults is thread-safe.
        var pool = New("NSAutoreleasePool");
        try { Send(Defaults, "setInteger:forKey:", value, Str(key)); }
        finally { Send(pool, "drain"); }
    }

    private void Publish(Reading reading)
    {
        _reading = reading;
        QueueRender();
    }

    private void QueueRender()
    {
        if (!_stopping && Interlocked.Exchange(ref _queued, 1) == 0) OnMainThread(_target);
    }

    private void Render(bool opening = false, Command? focus = null)
    {
        if (_panel == null) return;
        var reading = _reading;
        var now = DateTimeOffset.Now;
        var visible = opening || _panel.IsVisible;
        _plugins.Publish(reading);
        var resets = _page is Page.Credits or Page.Usage
            ? _resets.Current?.State(reading.Snapshot, !reading.Refreshing && !reading.Failed) ?? new MacResetState()
            : null;
        var credits = visible && _page is Page.Home or Page.Credits ? _plugins.Credits : null;
        if (visible && _page == Page.Credits && credits is null &&
            resets is { Busy: true } or { Pending: true } or { StorageError: true } or { ManualResult: not null })
            credits = new(null, null, null, []);
        if (_page == Page.Credits && credits == null)
        {
            _page = Page.Home;
            _creditPages = null;
            focus = Command.Credits;
        }
        _creditPages?.SelectAccount(reading.AccountScope);
        var overview = visible && _page == Page.Home ? _plugins.Overview(now) : null;
        var view = QuotaPanel.From(reading, _mode, overview);
        var activity = _activity.State;
        _sessions.Update(activity, now);
        Send(_button, "setTitle:", Str(view.Title));
        Send(_button, "setImagePosition:", view.Title.Length == 0 ? 1 : 2);
        _activityIcon?.Update(_sessions.Sessions);
        var summary = Str(view.Tooltip + _sessions.Summary);
        Send(_button, "setToolTip:", summary);
        Send(_button, "setAccessibilityLabel:", summary);
        if (visible)
        {
            // Reuse the visible clock near expiry, without another query or background timer.
            bool fastClock = _page == Page.Home && _sessions.Sessions.Count > 0 ||
                credits?.Resets?.Expirations is [var first, ..] && first > now && first <= now.AddMinutes(1);
            if (_showing && (_tick == 0 || _fastClock != fastClock))
            {
                StopTick();
                _fastClock = fastClock;
                _tick = ScheduleTick(_target, seconds: fastClock ? 1 : 30);
            }
            _panel.Display(_page switch
            {
                Page.Activity => ActivitySetupPanel.Build(activity),
                Page.Plugins => PluginSettingsPanel.Build(_plugins.Catalog, _updates.State.HandingOff),
                Page.Usage => PluginSettingsPanel.Usage(resets!, _updates.State.HandingOff),
                Page.Credits => CreditPanel.Build(credits!, view, now, _creditPages,
                    _updates.State.HandingOff, reading.Refreshing, resets),
                _ => PanelLayout.Build(view, reading, _page == Page.Settings, _provider.LastLocation?.Executable,
                    _manual, _updates.State, _checkOnLaunch, activity,
                    size => _sessions.Page(now, visible: _showing && !opening, size),
                    _page == Page.Home ? _plugins.Tokens(now) : null, credits, now, _panel.AvailableHeight)
            }, focus);
        }
    }

    private void Toggle()
    {
        if (_panel == null || _relaunch != null || _resetDialog != null) return;
        if (_panel.IsVisible)
        {
            _panel.Close();
            return;
        }
        if (Get(_button, "window") == 0)
        {
            Reopen();
            return;
        }
        Send(_application, "activate");
        Render(opening: true);
        ShowPopover(_panel.Popover, _button);
    }

    private void StopTick()
    {
        if (_tick == 0) return;
        Send(_tick, "invalidate");
        _tick = 0;
    }

    private void Reopen()
    {
        // Finder can relaunch a running agent whose menu item is hidden by a notch.
        _panel?.Close();
        Send(_application, "activate");
        var summary = QuotaPanel.From(_reading, _mode).Tooltip + _sessions.Summary;
        bool anchored = Get(_button, "window") != 0;
        if (!anchored) summary += Text("\n菜单栏空间不足，可尝试切换为仅图标。", "\nTry icon only to save menu bar space.");
        int choice = Dialogs.Alert("StellaTide", summary, anchored ? Text("打开面板", "Open panel") : Text("取消", "Cancel"),
            Text("仅图标", "Icon only"), Text("退出星汐", "Quit StellaTide"));
        if (choice == 0 && anchored && Get(_button, "window") != 0) Toggle();
        if (choice == 1) SetMode(MenuMode.Icon);
        if (choice == 2) Perform(Command.Quit);
    }

    private void SetMode(MenuMode mode)
    {
        _mode = mode;
        Send(Defaults, "setInteger:forKey:", (nint)mode, Str(ModeKey));
        Render();
    }

    private void SelectChannel(nint picker)
    {
        var state = _updates.State;
        var action = NativePanel.ReadChannelAction(picker, state.Access.Preferred == UpdateChannel.GitHubPersonal);
        if (_relaunch != null || !state.CanChangeChannel || _tokenDialog != null) return;
        if (action == ChannelAction.Anonymous || action == ChannelAction.Personal && state.Access.HasToken)
        {
            _updates.SelectChannel(action == ChannelAction.Personal
                ? UpdateChannel.GitHubPersonal : UpdateChannel.GitHubAnonymous);
            return;
        }
        if (action != ChannelAction.Personal &&
            (!state.Access.HasToken || action is not (ChannelAction.Replace or ChannelAction.Remove))) return;

        // Finish menu tracking and closing the transient popover before opening
        // the modal editor. Otherwise the popover can take back keyboard focus.
        _tokenDialog = action;
        if (_panel?.IsVisible == true) _panel.Close();
        else OnMainThread(_target, "editToken:");
    }

    private void EditToken()
    {
        if (_tokenDialog is not { } action) return;
        _tokenDialog = null;
        if (_relaunch != null || !_updates.State.CanChangeChannel) return;
        Send(_application, "activate");
        if (action == ChannelAction.Remove)
        {
            if (Dialogs.Alert(Text("从钥匙串移除 GitHub 令牌？", "Remove GitHub token from Keychain?"),
                Text("星汐将改用匿名查询。GitHub 上的令牌仍然有效。",
                    "StellaTide will use anonymous checks. The token will remain valid on GitHub."),
                Text("取消", "Cancel"), Text("移除", "Remove")) == 1)
                _ = _updates.RemoveTokenAsync();
        }
        else if (Dialogs.RequestGitHubToken(action == ChannelAction.Replace) is { } candidate)
        {
            _ = _updates.VerifyAndSaveAsync(candidate);
        }
        if (!_stopping && _panel?.IsVisible == false && Get(_button, "window") != 0)
        {
            _page = Page.Settings;
            Toggle();
        }
    }

    private void Perform(Command command)
    {
        if (_relaunch != null || (_updates.State.HandingOff && command != Command.Settings)) return;
        switch (command)
        {
            case Command.Refresh:
                if (_page == Page.Home) _plugins.RequestRefreshAfterQuota();
                _resets.Start();
                _ = _monitor.RefreshAsync();
                break;
            case Command.Credits:
                if (_page != Page.Home) return;
                _sessions.ClearTitles();
                _creditPages = new();
                _page = Page.Credits;
                Render(focus: Command.CreditsBack);
                break;
            case Command.CreditsBack:
                _creditPages = null;
                _page = Page.Home;
                Render(focus: Command.Credits);
                break;
            case Command.PreviousCredits:
            case Command.NextCredits:
            case Command.PreviousModels:
            case Command.NextModels:
                _creditPages?.Move(command);
                Render(focus: command);
                break;
            case Command.Settings:
                _page = _page == Page.Settings ? Page.Home : Page.Settings;
                _sessions.Hide();
                Render();
                break;
            case Command.PluginSettings:
                _page = Page.Plugins;
                Render();
                break;
            case Command.UsageSettings:
                if (_page != Page.Plugins) return;
                _page = Page.Usage;
                Render();
                break;
            case Command.ActivitySettings:
                _page = Page.Activity;
                _ = _activity.RefreshAsync();
                Render();
                break;
            case Command.ActivityBack:
                _activity.CancelPreview();
                _page = Page.Settings;
                Render();
                break;
            case Command.CheckActivity:
                _ = _activity.RefreshAsync();
                Render();
                break;
            case Command.ToggleActivity:
                _ = _activity.SetEnabledAsync(!_activity.State.Enabled);
                Render();
                break;
            case Command.PreviewHooks:
            case Command.PreviewRemoval:
                _ = _activity.PreviewAsync(command == Command.PreviewHooks
                    ? ActivityHookChangeKind.Install : ActivityHookChangeKind.Uninstall);
                Render();
                break;
            case Command.CancelHooks:
                _activity.CancelPreview();
                Render();
                break;
            case Command.ApplyHooks:
                if (_activity.State.Preview is { } preview) _ = _activity.ApplyAsync(preview);
                Render();
                break;
            case Command.PreviousSessions:
            case Command.NextSessions:
                _sessions.Move(command == Command.NextSessions ? 1 : -1);
                Render();
                break;
            case Command.FiveHours: SetMode(MenuMode.FiveHours); break;
            case Command.Weekly: SetMode(MenuMode.Weekly); break;
            case Command.Lowest: SetMode(MenuMode.Lowest); break;
            case Command.Icon: SetMode(MenuMode.Icon); break;
            case Command.ChooseCli:
                _panel?.Close();
                if (Dialogs.ChooseCli() is { } path)
                {
                    _manual = true;
                    _ = _activity.SelectExecutableAsync(path);
                    _provider.SelectExecutable(path);
                }
                break;
            case Command.Automatic:
                _manual = false;
                _ = _activity.SelectExecutableAsync(null);
                _provider.SelectExecutable(null);
                break;
            case Command.CheckOnLaunch:
                _checkOnLaunch = !_checkOnLaunch;
                Send(Defaults, "setInteger:forKey:", _checkOnLaunch ? 0 : 1, Str(DisableUpdateCheckKey));
                Render();
                break;
            case Command.CheckUpdates:
                _ = _updates.CheckAsync();
                break;
            case Command.Download:
                _ = _updates.DownloadAsync();
                break;
            case Command.BrowserDownload:
                if (_updates.BrowserDownload is { } download) Dialogs.DownloadInBrowser(download);
                break;
            case Command.CancelDownload:
                _updates.CancelDownload();
                break;
            case Command.RestartUpdate:
                _ = _updates.RestartAsync();
                break;
            case Command.ShowInFinder:
                if (_updates.FinderPath is { } destination) Dialogs.Reveal(destination);
                break;
            case Command.Export:
                if (_reading is { Refreshing: false, Report: { } report })
                {
                    _panel?.Close();
                    Dialogs.Export(report);
                }
                break;
            case Command.Quit:
                Send(_application, "terminate:", 0);
                break;
        }
    }

    private void FatalError()
    {
        _fatal = true;
        try
        {
            Dialogs.Alert("StellaTide · MAC_UI_FAILED",
                Text("无法显示菜单栏面板，请反馈上方编号。", "Could not display the panel. Report the code above."),
                Text("退出", "Quit"));
            Send(_application, "terminate:", 0);
        }
        catch (Exception)
        {
            Environment.Exit(1);
        }
    }

    public void Dispose()
    {
        if (_stopping) return;
        _stopping = true;
        _resetDialog?.Response?.TrySetResult(false);
        var resets = _resets.Detach();
        StopTick();
        _sessions.Dispose();
        _activityIcon?.Dispose();
        if (_workspaceEvents != 0) Send(_workspaceEvents, "removeObserver:", _target);
        if (_clockEvents != 0) Send(_clockEvents, "removeObserver:", _target);
        if (_item != 0)
        {
            Send(Get(Class("NSStatusBar"), "systemStatusBar"), "removeStatusItem:", _item);
            Send(_item, "release");
        }
        // NSApplication.terminate: exits without returning from run. Drain the
        // CLI and any pending .part cleanup without waiting for a UI callback.
        try
        {
            Task.WhenAll(resets?.StopAsync() ?? Task.CompletedTask,
                    _plugins.DisposeAsync().AsTask(), _monitor.DisposeAsync().AsTask(),
                    _updates.DisposeAsync().AsTask(), _activity.DisposeAsync().AsTask())
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (resets?.Release(_cleanTermination) == false)
                Console.Error.WriteLine("StellaTide · MAC_RESET_PREFERENCES");
        }
        catch (Exception)
        {
            Console.Error.WriteLine("StellaTide · MAC_SHUTDOWN_TIMEOUT");
        }
    }
}
