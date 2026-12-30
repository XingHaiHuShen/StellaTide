using System.Runtime.InteropServices;
using StellaTide.Application;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Antigravity;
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
    internal enum Page { Home, Settings, General, Activity, Plugins, Usage, Credits, Sources, Sessions }

    private const string DisabledPluginsKey = "DisabledPlugins";
    private const string DisableUpdateCheckKey = "DisableUpdateCheckOnLaunch";
    private const string UpdateChannelKey = "GitHubUpdateChannel";
    private MacCodexRun? _codex;
    private readonly AntigravityMonitor _antigravity =
        new(path => new AntigravityUsageProvider(MacAntigravityLocator.Locate, path).ReadAsync,
            createTokens: static () => MacAntigravityTranscripts.Create().ReadUsage);
    private readonly MacSessionList _sessions;
    private MacPanelPlugins _plugins;
    private readonly MacUpdater _updates;
    private readonly nint _framework = NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
    private static readonly Reading Inactive = new(Refreshing: false);
    private Reading CurrentReading => _codex?.Reading ?? Inactive;
    private volatile bool _stopping;
    private int _queued;
    private nint _application;
    private nint _target;
    private nint _workspaceEvents;
    private nint _systemEvents;
    private nint _item;
    private nint _button;
    private nint _tick;
    private NativePanel? _panel;
    private MenuActivityIcon? _activityIcon;
    private volatile Page _page;
    private Page _activityBackPage = Page.Settings;
    private CreditPages? _creditPages;
    private bool _showing;
    private bool _fastClock;
    // This choice lasts until quit, including a Codex disable/enable cycle.
    private string? _codexPath;
    private bool _checkOnLaunch;
    private bool _cleanTermination;
    private bool _fatal;
    private ChannelAction? _tokenDialog;
    private Guid? _relaunch;
    private readonly CancellationTokenSource _handoffLifetime = new();
    private readonly MacRelaunchDecision _handoff = new();

    internal MenuApplication(Guid? relaunch = null)
    {
        _relaunch = relaunch;
        var pool = New("NSAutoreleasePool");
        try
        {
            _plugins = CreatePlugins(Get(Defaults, "integerForKey:", Str(DisabledPluginsKey)), null);
            var choice = (int)Get(Defaults, "integerForKey:", Str(UpdateChannelKey));
            _updates = new(new MacGitHubUpdates(), DownloadDestination.DownloadsFolder, InstallUpdateAsync,
                new MacUpdatePreferences(new MacUpdateKeychain(), choice, value => SavePreference(UpdateChannelKey, value)),
                MacUpdateInstaller.CheckLocation);
        }
        finally { Send(pool, "drain"); }
        _sessions = new MacSessionList(QueueRender);
        _antigravity.Changed += QueueRender;
        _updates.Changed += () =>
        {
            if (_page == Page.Settings || _updates.State.Stage != UpdateStage.Downloading) QueueRender();
        };
    }

    internal void Run()
    {
        var pool = New("NSAutoreleasePool");
        Mutex? instance = null;
        try
        {
            instance = MacMenuInstance.TryOpen(_relaunch);
            if (instance == null) return;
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
            instance?.Dispose();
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
        // NSApplicationTerminateReply is an NSUInteger on arm64.
        NativeClass.Bind<NativeClass.TerminateMethod>(cls, "applicationShouldTerminate:",
            (_, _, _) => !_fatal && _handoff.DeferQuit() ? 2u : 1u, "Q@:@"); // Later / Now
        Bind("applicationWillTerminate:", _ =>
        {
            _cleanTermination = !_fatal;
            Dispose();
        });
        Bind("togglePanel:", _ => Toggle());
        Bind("performAction:", sender =>
        {
            var action = (Command)(int)Get(sender, "tag");
            if (action is Command.ToggleCodex or Command.ToggleAntigravity or Command.ToggleIconOnly)
                ToggleSourceOption(sender, action);
            else if (action is Command.PinCodexFiveHour or Command.PinCodexWeekly or
                Command.PinGeminiFiveHour or Command.PinGeminiWeekly or
                Command.PinThirdPartyFiveHour or Command.PinThirdPartyWeekly)
            {
                if (_panel?.CurrentPart(sender) is Control { Enabled: true, PinArea: not null } pin &&
                    pin.Action == action) Perform(action);
            }
            else if (action is Command.UseReset or Command.ToggleAutoReset) HandleReset(sender);
            else if (action is Command.EnableLogin or Command.DisableLogin) ChangeLogin(sender);
            else Perform(action, sender);
        });
        Bind("togglePlugin:", sender =>
        {
            if (_page != Page.Plugins || _relaunch != null || _updates.State.HandingOff) return;
            _plugins.SetEnabled((int)Get(sender, "tag"), Get(sender, "state") == 1);
            ApplyTokenModules();
            Render();
        });
        Bind("selectChannel:", SelectChannel);
        Bind("selectGeneral:", SelectGeneral);
        Bind("selectAnalysisRange:", sender =>
        {
            if (_page != Page.Home || !_sources.IsEnabled(_viewing) || !AnalysisEnabled ||
                _relaunch != null || _updates.State.HandingOff ||
                _panel?.CurrentPart(sender) is not AnalysisRangePicker picker || picker.Source != _viewing ||
                picker.Selection(Get(sender, "selectedSegment")) is not { } range) return;
            if (_viewing == QuotaSource.Antigravity) _antigravityRange = range;
            else _plugins.SelectAnalysisRange(range);
            Render();
        });
        Bind("applicationDidBecomeActive:", _ =>
        {
            if (_page == Page.General && _relaunch == null) RefreshLoginStatus();
        });
        Bind("screensChanged:", _ => QueueRender());
        Bind("localeChanged:", _ => OnMainThread(_target, "refreshLocale:"));
        Bind("refreshLocale:", _ =>
        {
            ApplyLanguage();
            Render();
        });
        Bind("displayOptions:", _ => OnMainThread(_target, "refreshAppearance:"));
        Bind("refreshAppearance:", _ =>
        {
            ApplyAppearance();
            Render();
        });
        NativeClass.Bind<NativeClass.Observer>(cls, "observeValueForKeyPath:ofObject:change:context:",
            (_, _, _, _, _, _) =>
            {
                try { if (!_stopping) OnMainThread(_target, "refreshAppearance:"); }
                catch (Exception) { FatalError(); }
            }, "v@:@@@^v");
        Bind("editToken:", _ => EditToken());
        Bind("confirmReset:", _ => ConfirmReset());
        Bind("resetInvalidated:", _ => ResetAccountWarning(revoking: false));
        Bind("resetRevocationFailed:", _ => ResetAccountWarning(revoking: true));
        Bind("sourceDialog:", _ => ShowSourceDialog());
        Bind("chooseSources:", _ =>
        {
            if (_relaunch == null && !_sources.SetupComplete && _panel?.IsVisible == false &&
                Get(_button, "window") != 0) Toggle();
        });
        Bind("clockChanged:", _ => OnMainThread(_target, "recheckClock:"));
        Bind("wake:", _ => OnMainThread(_target, "recheckWake:"));
        Bind("recheckClock:", _ => RecheckClock());
        Bind("recheckWake:", sender =>
        {
            RecheckClock();
            if (_relaunch != null || _codex is not { } run) return;
            _ = run.Monitor.RefreshAsync();
            if (run.Activity.State is { Enabled: true, Busy: false, Preview: null }) _ = run.Activity.RefreshAsync();
        });
        Bind("confirmRelaunch:", sender =>
        {
            if (_relaunch is { } id) _ = ConfirmLaunchAsync(id);
        });
        Bind("checkRelaunch:", _ => _handoff.MarkReady());
        Bind("acceptRelaunch:", _ => FinishRelaunch(accepted: true));
        Bind("acceptWithWarning:", _ => FinishRelaunch(accepted: true, grantWarning: true));
        Bind("rejectRelaunch:", _ => FinishRelaunch(accepted: false));
        Bind("revealUpdate:", _ =>
        {
            if (_updates.State.Stage == UpdateStage.ManualInstall && _updates.FinderPath is { } zip)
                Dialogs.Reveal(zip);
        });
        Bind("refreshView:", _ =>
        {
            Interlocked.Exchange(ref _queued, 0);
            // After a successful handoff only the new menu may show a warning.
            // A rollback leaves this process responsible for displaying it.
            if (!_updates.State.HandingOff && _codex?.Resets.TakeGrantWarning() == true) ShowGrantWarning();
            if (_updates.State.Stage == UpdateStage.Installed) Send(_application, "terminate:", 0);
            else Render();
        });
        Bind("tick:", _ =>
        {
            if (_page is Page.Home or Page.Credits or Page.Usage or Page.Sessions && _panel?.IsVisible == true) Render();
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
            _codex?.Activity.CancelPreview();
            if (_sourceDialog == null && _resetDialog == null && _tokenDialog == null)
                ResetTemporaryView();
            _sessions.Hide();
            _panel?.Clear();
            StopTick();
            if (_tokenDialog != null) OnMainThread(_target, "editToken:");
            if (_resetDialog != null) OnMainThread(_target, "confirmReset:");
            if (_sourceDialog != null) OnMainThread(_target, "sourceDialog:");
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

    private void RecheckClock()
    {
        if (_relaunch != null) return;
        _codex?.Resets.Current?.Recheck();
        _antigravity.RecheckClock(_page == Page.Home && _viewing == QuotaSource.Antigravity && _panel?.IsVisible == true);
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
        _general = MacGeneralPreferences.Load(key => Get(Defaults, "integerForKey:", Str(key)));
        ApplyLanguage();
        _checkOnLaunch = Get(Defaults, "integerForKey:", Str(DisableUpdateCheckKey)) == 0;
        _panel = new NativePanel(_target, _button);
        _workspaceEvents = Get(Get(Class("NSWorkspace"), "sharedWorkspace"), "notificationCenter");
        ObserveWake(_workspaceEvents, _target, _framework);
        ObserveDisplayOptions(_workspaceEvents, _target);
        _systemEvents = Get(Class("NSNotificationCenter"), "defaultCenter");
        ObserveClock(_systemEvents, _target);
        ObserveScreens(_systemEvents, _target);
        ObserveLocale(_systemEvents, _target);
        ObserveAppearance(_application, _target);
        _observingAppearance = true;
        ApplyAppearance();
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
            bool warn = await MacRelaunch.ConfirmAsync(id, Environment.ProcessPath!, Program.VersionNumber,
                _handoffLifetime.Token, token =>
                {
                    OnMainThread(_target, "checkRelaunch:");
                    return _handoff.Ready.WaitAsync(token);
                }).ConfigureAwait(false);
            if (!_stopping) OnMainThread(_target, warn ? "acceptWithWarning:" : "acceptRelaunch:");
        }
        catch (Exception)
        {
            if (!_stopping) OnMainThread(_target, "rejectRelaunch:");
        }
    }

    private void FinishRelaunch(bool accepted, bool grantWarning = false)
    {
        if (_handoff.Finish())
        {
            if (grantWarning) Console.Error.WriteLine("StellaTide · MAC_RESET_PREFERENCES");
            Set(_application, "replyToApplicationShouldTerminate:", true);
            return;
        }
        if (!accepted)
        {
            Send(_application, "terminate:", 0);
            return;
        }
        StartMonitoring();
        if (grantWarning) ShowGrantWarning();
    }

    private void StartMonitoring()
    {
        bool upgraded = _relaunch != null;
        if (upgraded) Set(_item, "setVisible:", true);
        _relaunch = null;
        LoadSources(upgraded);
        if (_checkOnLaunch) _ = _updates.CheckAsync(atLaunch: true);
    }

    private static nint Defaults => Get(Class("NSUserDefaults"), "standardUserDefaults");

    private static void SaveActivityPreference(bool enabled) => SavePreference(MacSourceStore.ActivityKey, enabled ? 1 : 0);

    private static void SavePreference(string key, int value)
    {
        // Confirmed hook and keychain edits finish on worker threads with no
        // AppKit run-loop autorelease pool. NSUserDefaults is thread-safe.
        var pool = New("NSAutoreleasePool");
        try { Send(Defaults, "setInteger:forKey:", value, Str(key)); }
        finally { Send(pool, "drain"); }
    }

    private void QueueRender()
    {
        if (!_stopping && Interlocked.Exchange(ref _queued, 1) == 0) OnMainThread(_target);
    }

    private void Render(bool opening = false, Command? focus = null)
    {
        if (_panel == null) return;
        var reading = CurrentReading;
        var sources = SourceState();
        var now = DateTimeOffset.Now;
        var visible = opening || _panel.IsVisible;
        _plugins.Publish(reading);
        var resets = _page is Page.Credits or Page.Usage
            ? _codex?.Resets.Current?.State(reading.Snapshot, !reading.Refreshing && !reading.Failed) ?? new MacResetState()
            : null;
        bool showCodex = visible && _codex != null && (_page == Page.Credits ||
            _page == Page.Home && _viewing == QuotaSource.Codex);
        var credits = showCodex ? _plugins.Credits : null;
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
        var overview = showCodex && _page == Page.Home ? _plugins.Overview(now, _general.TimeFormat) : null;
        var view = QuotaPanel.From(reading, _general.Mode, overview, _general.TimeFormat);
        var activity = _codex?.Activity.State ?? new MacActivityState();
        _sessions.Update(activity, now);
        var menu = sources.Menu(view);
        Send(_button, "setTitle:", Str(menu.Title));
        Send(_button, "setImagePosition:", menu.Title.Length == 0 ? 1 : 2);
        _activityIcon?.Update(_sessions.IconStates);
        var summary = Str(menu.Tooltip + _sessions.Summary);
        Send(_button, "setToolTip:", summary);
        Send(_button, "setAccessibilityLabel:", summary);
        if (visible)
        {
            // Reuse the visible clock near expiry, without another query or background timer.
            bool fastClock = _page == Page.Sessions && _sessions.Sessions.Count > 0 ||
                credits?.Resets?.Expirations is [var first, ..] && first > now && first <= now.AddMinutes(1);
            if (_showing && (_tick == 0 || _fastClock != fastClock))
            {
                StopTick();
                _fastClock = fastClock;
                _tick = ScheduleTick(_target, seconds: fastClock ? 1 : 30);
            }
            var tokens = HomeTokens(now);
            _panel.Display(_page switch
            {
                Page.Activity => ActivitySetupPanel.Build(activity),
                Page.Sources => SourceSettingsPanel.Build(sources, reading, _updates.State.HandingOff),
                Page.Sessions => PanelLayout.Sessions(size => _sessions.Page(now, visible: _showing && !opening, size),
                    _panel.AvailableHeight, _updates.State.HandingOff),
                Page.General => GeneralSettingsPanel.Build(view, _general, _login, _updates.State.HandingOff, _loginSettingsFailed, sources),
                Page.Plugins => PluginSettingsPanel.Build(_plugins.Catalog, _updates.State.HandingOff, sources),
                Page.Usage => PluginSettingsPanel.Usage(resets!, _updates.State.HandingOff, _general.TimeFormat),
                Page.Credits => CreditPanel.Build(credits!, view, now, _creditPages,
                    _updates.State.HandingOff, reading.Refreshing, resets),
                _ => PanelLayout.Build(view, reading, _page == Page.Settings, _codex?.Provider.LastLocation?.Executable,
                    _codexPath != null, _updates.State, _checkOnLaunch, activity,
                    tokens.Chart, credits, now, _panel.AvailableHeight,
                    sources with { SessionStates = _sessions.IconStates }, tokens.Analysis)
            }, focus, (int)_page);
        }
    }

    private void Toggle()
    {
        if (_panel == null || _relaunch != null || _resetDialog != null || _sourceDialog != null) return;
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
        if (!_sources.SetupComplete) _page = Page.Sources;
        if (_page == Page.Home && _viewing == QuotaSource.Antigravity && _sources.AntigravityEnabled)
            _antigravity.Refresh(force: false);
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
        var summary = SourceState().Menu(QuotaPanel.From(CurrentReading, _general.Mode,
            timeFormat: _general.TimeFormat)).Tooltip + _sessions.Summary;
        bool anchored = Get(_button, "window") != 0;
        if (!anchored) summary += Text("\n菜单栏空间不足，可尝试切换为仅图标。", "\nTry icon only to save menu bar space.");
        int choice = Dialogs.Alert("StellaTide", summary, anchored ? Text("打开面板", "Open panel") : Localize("Common_Cancel"),
            Text("仅图标", "Icon only"), Text("退出星汐", "Quit StellaTide"));
        if (choice == 0 && anchored && Get(_button, "window") != 0) Toggle();
        if (choice == 1) SetIconOnly(true);
        if (choice == 2) Perform(Command.Quit);
    }

    internal static (UpdateChannel? Channel, ChannelAction? Dialog) ChannelSelection(UpdateState state, ChannelAction action)
    {
        if (!state.CanChangeChannel) return default;
        return action switch
        {
            ChannelAction.Anonymous => (UpdateChannel.GitHubAnonymous, null),
            ChannelAction.Personal when state.Access.HasToken => (UpdateChannel.GitHubPersonal, null),
            ChannelAction.Personal => (null, action),
            ChannelAction.Replace or ChannelAction.Remove when state.Access.HasToken => (null, action),
            _ => default
        };
    }

    private void SelectChannel(nint picker)
    {
        var state = _updates.State;
        var action = NativePanel.ReadChannelAction(picker, state.Access.Preferred == UpdateChannel.GitHubPersonal);
        if (_relaunch != null || _tokenDialog != null) return;
        var selection = ChannelSelection(state, action);
        if (selection.Channel is { } channel)
        {
            _updates.SelectChannel(channel);
            return;
        }
        if (selection.Dialog is not { } dialog) return;

        // Finish menu tracking and closing the transient popover before opening
        // the modal editor. Otherwise the popover can take back keyboard focus.
        _tokenDialog = dialog;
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
                Localize("Common_Cancel"), Localize("Update_RemoveToken")) == 1)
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

    internal static (Page Destination, Command? Focus) SettingsNavigation(Page current, Page generalBack, Page pluginsBack) =>
        current switch
        {
            Page.Settings => (Page.Home, null),
            Page.General => (generalBack, Command.GeneralSettings),
            Page.Plugins => (pluginsBack, Command.PluginSettings),
            Page.Usage => (Page.Settings, Command.PluginSettings),
            _ => (Page.Settings, null)
        };

    private void Perform(Command command, nint sender = 0)
    {
        if (_relaunch != null || (_updates.State.HandingOff && command != Command.Settings)) return;
        if (PerformSourceCommand(command)) return;
        var run = _codex;
        switch (command)
        {
            case Command.Refresh:
                if (_page == Page.Home && _viewing == QuotaSource.Antigravity && _sources.AntigravityEnabled)
                    _antigravity.Refresh();
                else run?.Refresh(_plugins, withTokens: _page == Page.Home);
                break;
            case Command.Credits when run != null:
                if (_page != Page.Home || _viewing != QuotaSource.Codex) return;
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
                var navigation = SettingsNavigation(_page, _generalBackPage, _pluginsBackPage);
                _page = navigation.Destination;
                _sessions.Hide();
                Render(focus: navigation.Focus);
                break;
            case Command.GeneralSettings:
                if (_page is not (Page.Settings or Page.Home)) return;
                _generalBackPage = _page;
                _page = Page.General;
                RefreshLoginStatus();
                break;
            case Command.PluginSettings:
                if (_page is Page.Settings or Page.Home) _pluginsBackPage = _page;
                _page = Page.Plugins;
                Render();
                break;
            case Command.UsageSettings when run != null:
                if (_page != Page.Plugins) return;
                _page = Page.Usage;
                Render();
                break;
            case Command.ActivitySettings when run != null:
                if (_page is not (Page.Settings or Page.Sessions)) return;
                _activityBackPage = _page;
                _sessions.ClearTitles();
                _page = Page.Activity;
                _ = run.Activity.RefreshAsync();
                Render(focus: Command.ActivityBack);
                break;
            case Command.ActivityBack:
                if (_page != Page.Activity) return;
                run?.Activity.CancelPreview();
                _page = _activityBackPage;
                Render(focus: Command.ActivitySettings);
                break;
            case Command.CheckActivity when run != null:
                _ = run.Activity.RefreshAsync();
                Render();
                break;
            case Command.ToggleActivity when run != null:
                if (_plugins.Catalog.SessionActivity is { } plugin && !run.Activity.State.Busy)
                    _ = plugin.SetEnabledAsync(!plugin.Enabled);
                Render();
                break;
            case Command.PreviewHooks or Command.PreviewRemoval when run != null:
                _ = run.Activity.PreviewAsync(command == Command.PreviewHooks
                    ? ActivityHookChangeKind.Install : ActivityHookChangeKind.Uninstall);
                Render();
                break;
            case Command.CancelHooks when run != null:
                run.Activity.CancelPreview();
                Render();
                break;
            case Command.ApplyHooks when run != null:
                if (run.Activity.State.Preview is { } preview) _ = run.Activity.ApplyAsync(preview);
                Render();
                break;
            case Command.PreviousSessions:
            case Command.NextSessions:
                _sessions.Move(command == Command.NextSessions ? 1 : -1);
                Render();
                break;
            case Command.LoginSettings:
                if (_page != Page.General) return;
                _loginSettingsFailed = !_loginItem.OpenSettings();
                if (_loginSettingsFailed) Render();
                break;
            case Command.ChooseCli when run != null:
                _panel?.Close();
                if (Dialogs.ChooseCli() is { } path)
                {
                    _codexPath = path;
                    run.SelectExecutable(path);
                }
                break;
            case Command.Automatic when run != null:
                _codexPath = null;
                run.SelectExecutable(null);
                break;
            case Command.Export:
                if (CurrentReading is { Refreshing: false, Report: { } report })
                {
                    _panel?.Close();
                    Dialogs.Export(report);
                }
                break;
            case Command.Quit:
                Send(_application, "terminate:", 0);
                break;
            default:
                if (_page == Page.Settings)
                    UpdateHandler(_panel?.CurrentPart(sender), command)?.Invoke(this);
                break;
        }
    }

    // An update can replace a button while AppKit is delivering its action.
    // Use the current layout for availability and let MacUpdater recheck the operation.
    internal static Action<MenuApplication>? UpdateHandler(Part? sender, Command command)
    {
        if (sender is not Control { Enabled: true } button || button.Action != command) return null;
        return command switch
        {
            Command.CheckOnLaunch => static app =>
            {
                app._checkOnLaunch = !app._checkOnLaunch;
                Send(Defaults, "setInteger:forKey:", app._checkOnLaunch ? 0 : 1, Str(DisableUpdateCheckKey));
                app.Render();
            },
            Command.CheckUpdates => static app => _ = app._updates.CheckAsync(),
            Command.Download => static app => _ = app._updates.DownloadAsync(),
            Command.BrowserDownload => static app =>
            {
                if (app._updates.BrowserDownload is { } download) Dialogs.DownloadInBrowser(download);
            },
            Command.CancelDownload => static app => app._updates.CancelDownload(),
            Command.RestartUpdate => static app => _ = app._updates.RestartAsync(),
            Command.ShowInFinder => static app =>
            {
                if (app._updates.State.Stage == UpdateStage.RecoveryRequired)
                {
                    if (app._updates.FinderPath is { } backup) Dialogs.Reveal(backup);
                }
                else if (app._updates.State.Stage is UpdateStage.Downloaded or UpdateStage.ManualInstall)
                    _ = app.RevealVerifiedUpdateAsync();
            },
            _ => null
        };
    }

    private async Task RevealVerifiedUpdateAsync()
    {
        await _updates.PrepareForFinderAsync().ConfigureAwait(false);
        if (!_stopping && _updates.State.Stage == UpdateStage.ManualInstall)
            OnMainThread(_target, "revealUpdate:");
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
        _handoffLifetime.Cancel();
        _handoffLifetime.Dispose();
        _resetDialog?.Response?.TrySetResult(false);
        StopTick();
        _sessions.Dispose();
        _antigravity.Changed -= QueueRender;
        _activityIcon?.Dispose();
        if (_observingAppearance) Send(_application, "removeObserver:forKeyPath:", _target, Str("effectiveAppearance"));
        if (_workspaceEvents != 0) Send(_workspaceEvents, "removeObserver:", _target);
        if (_systemEvents != 0) Send(_systemEvents, "removeObserver:", _target);
        if (_item != 0)
        {
            Send(Get(Class("NSStatusBar"), "systemStatusBar"), "removeStatusItem:", _item);
            Send(_item, "release");
        }
        // NSApplication.terminate: exits without returning from run. Drain the
        // CLI and any pending .part cleanup without waiting for a UI callback.
        try
        {
            Task.WhenAll(_stoppingCodex, _codex?.StopAsync(_plugins, _cleanTermination, revoke: false)
                    ?? _plugins.DisposeAsync().AsTask(), _antigravity.DisposeAsync().AsTask(),
                    _updates.DisposeAsync().AsTask())
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            Console.Error.WriteLine("StellaTide · MAC_SHUTDOWN_TIMEOUT");
        }
    }
}
