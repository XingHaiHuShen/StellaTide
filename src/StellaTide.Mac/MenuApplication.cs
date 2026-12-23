using System.Runtime.InteropServices;
using StellaTide.Application;
using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Mac.Views;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac;

// AppKit owns the UI thread. UsageMonitor serializes background reads and raises
// its state events under one lock. Publish an immutable reading to the next UI tick.
internal sealed class MenuApplication : IDisposable
{
    private const string ModeKey = "MenuDisplayMode";
    private const string DisableUpdateCheckKey = "DisableUpdateCheckOnLaunch";
    private readonly MacUsageProvider _provider = new();
    private readonly UsageMonitor _monitor;
    private readonly MacUpdater _updates = new(new MacGitHubUpdates(), DownloadDestination.DownloadsFolder,
        MacUpdateInstaller.InstallAsync);
    private readonly nint _framework = NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
    private volatile Reading _reading = new();
    private volatile bool _stopping;
    private int _queued;
    private nint _application;
    private nint _target;
    private nint _workspaceEvents;
    private nint _item;
    private nint _button;
    private nint _tick;
    private NativePanel? _panel;
    private MenuMode _mode;
    private volatile bool _settings;
    private bool _manual;
    private bool _checkOnLaunch;
    private Guid? _relaunch;

    internal MenuApplication(Guid? relaunch = null)
    {
        _relaunch = relaunch;
        // Allow the probe's individual version, handshake and quota deadlines to
        // produce a useful diagnostic before the monitor's outer cancellation.
        _monitor = new UsageMonitor(_provider, requestTimeout: TimeSpan.FromSeconds(40));
        _monitor.RefreshStarted += () => Publish(_reading with { Refreshing = true });
        _monitor.AccountChanged += () => Publish(new Reading());
        _monitor.SnapshotUpdated += snapshot => Publish(new Reading(snapshot, _provider.LastReport, Refreshing: false));
        _monitor.RefreshFailed += error => Publish(_reading.Failure(_provider.LastReport, error));
        _updates.Changed += () =>
        {
            if (_settings || _updates.State.Stage != UpdateStage.Downloading) QueueRender();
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
        Bind("applicationWillTerminate:", _ => Dispose());
        Bind("togglePanel:", _ => Toggle());
        Bind("performAction:", sender => Perform((Command)(int)Get(sender, "tag")));
        Bind("wake:", sender => { if (_relaunch == null) _ = _monitor.RefreshAsync(); });
        Bind("confirmRelaunch:", sender =>
        {
            if (_relaunch is { } id) _ = ConfirmLaunchAsync(id);
        });
        Bind("acceptRelaunch:", _ => StartMonitoring());
        Bind("rejectRelaunch:", _ => Send(_application, "terminate:", 0));
        Bind("refreshView:", _ =>
        {
            Interlocked.Exchange(ref _queued, 0);
            if (_updates.State.Stage == UpdateStage.Installed) Send(_application, "terminate:", 0);
            else Render();
        });
        Bind("tick:", _ =>
        {
            if (!_settings && _panel?.IsVisible == true) Render();
        });
        // A status item behind the camera housing may have a window even
        // though AppKit declines to show a popover. Don't run a hidden clock.
        Bind("popoverDidShow:", _ =>
        {
            StopTick();
            if (_panel?.IsVisible == true) _tick = ScheduleTick(_target);
        });
        Bind("popoverDidClose:", _ =>
        {
            _settings = false;
            StopTick();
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
        var icon = BrandIcon.Load(template: true);
        Send(_button, "setImage:", icon);
        Send(icon, "release");
        Send(_button, "setTarget:", _target);
        Send(_button, "setAction:", Sel("togglePanel:"));
        var saved = (int)Get(Defaults, "integerForKey:", Str(ModeKey));
        _mode = Enum.IsDefined((MenuMode)saved) ? (MenuMode)saved : MenuMode.FiveHours;
        _checkOnLaunch = Get(Defaults, "integerForKey:", Str(DisableUpdateCheckKey)) == 0;
        _panel = new NativePanel(_target);
        _workspaceEvents = Get(Get(Class("NSWorkspace"), "sharedWorkspace"), "notificationCenter");
        ObserveWake(_workspaceEvents, _target, _framework);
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
        _ = _monitor.StartAsync();
        if (_checkOnLaunch) _ = _updates.CheckAsync();
    }

    private static nint Defaults => Get(Class("NSUserDefaults"), "standardUserDefaults");

    private void Publish(Reading reading)
    {
        _reading = reading;
        QueueRender();
    }

    private void QueueRender()
    {
        if (!_stopping && Interlocked.Exchange(ref _queued, 1) == 0) OnMainThread(_target);
    }

    private void Render(bool opening = false)
    {
        if (_panel == null) return;
        var reading = _reading;
        var view = QuotaPanel.From(reading, _mode, DateTimeOffset.Now);
        Send(_button, "setTitle:", Str(view.Title));
        Send(_button, "setImagePosition:", view.Title.Length == 0 ? 1 : 2);
        Send(_button, "setToolTip:", Str(view.Tooltip));
        Send(_button, "setAccessibilityLabel:", Str(view.Tooltip));
        if (opening || _panel.IsVisible)
        {
            _panel.Display(PanelLayout.Build(view, reading, _settings, _provider.LastLocation?.Executable, _manual,
                _updates.State, _checkOnLaunch));
        }
    }

    private void Toggle()
    {
        if (_panel == null || _relaunch != null) return;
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
        var summary = QuotaPanel.From(_reading, _mode, DateTimeOffset.Now).Tooltip;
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

    private void Perform(Command command)
    {
        if (_relaunch != null || (_updates.State.HandingOff && command != Command.Settings)) return;
        switch (command)
        {
            case Command.Refresh:
                _ = _monitor.RefreshAsync();
                break;
            case Command.Settings:
                _settings = !_settings;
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
                    _provider.SelectExecutable(path);
                }
                break;
            case Command.Automatic:
                _manual = false;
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
        StopTick();
        if (_workspaceEvents != 0) Send(_workspaceEvents, "removeObserver:", _target);
        if (_item != 0)
        {
            Send(Get(Class("NSStatusBar"), "systemStatusBar"), "removeStatusItem:", _item);
            Send(_item, "release");
        }
        // NSApplication.terminate: exits without returning from run. Drain the
        // CLI and any pending .part cleanup without waiting for a UI callback.
        try
        {
            Task.WhenAll(_monitor.DisposeAsync().AsTask(), _updates.DisposeAsync().AsTask())
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            Console.Error.WriteLine("StellaTide · MAC_SHUTDOWN_TIMEOUT");
        }
    }
}
