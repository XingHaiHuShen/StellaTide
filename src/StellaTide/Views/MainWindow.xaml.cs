using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Settings;
using StellaTide.Infrastructure.Windows;
using StellaTide.Localization;
using StellaTide.Views.Controls;
using StellaTide.Views.ViewModels;

namespace StellaTide.Views;

public partial class MainWindow : Window
{
    private const double CompactBaseHeight = 236d;
    private const double CompactLimitRowHeight = 56d;

    private readonly WindowsSources _sources;
    private readonly TimeFormatPreferenceStore _timeStore;
    private readonly WindowsModuleSelection _sections;
    private TimeFormatPreference _timeFormat;
    private WindowsCodexRun? _run;
    private IDisposable? _quotaSubscription;
    private QuotaSource _viewing;
    private readonly ICodexLauncher _codexLauncher;
    private readonly DisplayModeStore _displayModeStore;
    private readonly WidgetDensityStore _densityStore;
    private readonly ScrollBarPreferenceStore _scrollBarStore;
    private readonly StartupRegistrationService _startupRegistration;
    private readonly TrayIconService _trayIcon;
    private readonly AppThemeController _themeController;
    private readonly AppLanguageController _languageController;
    private readonly UpdateService _updates;
    private readonly UpdatePreferenceStore? _updatePreferences;
    private bool _checkOnStartup;
    private string? _updateMenuText;
    private readonly TaskbarLabelWindow _taskbarLabel = new();
    private readonly WidgetVisibilityController _widgetVisibility;
    private readonly MainWindowCloseState _closeState;
    private SettingsView? _settingsView;
    private double _overviewScrollOffset;
    private WidgetDisplayMode _displayMode;
    private WidgetDensity _density;
    private bool _isActivityPreviewEnabled;
    private bool _shutdownStarted;
    private bool _moving;
    private bool _fitQueued;

    internal MainWindow(
        MainWindowCloseState closeState,
        WindowsSources sources,
        TimeFormatPreferenceStore timeStore,
        WindowsModuleSelection sections,
        ICodexLauncher codexLauncher,
        DisplayModeStore displayModeStore,
        WidgetDensityStore densityStore,
        ScrollBarPreferenceStore scrollBarStore,
        StartupRegistrationService startupRegistration,
        TrayIconService trayIcon,
        AppThemeController themeController,
        AppLanguageController languageController,
        UpdateService updates,
        UpdatePreferenceStore? updatePreferences)
    {
        _closeState = closeState;
        _sources = sources;
        _viewing = sources.Preferences.Pinned;
        _timeStore = timeStore;
        _timeFormat = timeStore.Load();
        _sections = sections;
        _codexLauncher = codexLauncher;
        _displayModeStore = displayModeStore;
        _densityStore = densityStore;
        _scrollBarStore = scrollBarStore;
        _startupRegistration = startupRegistration;
        _trayIcon = trayIcon;
        _themeController = themeController;
        _languageController = languageController;
        _updates = updates;
        _updatePreferences = updatePreferences;
        _checkOnStartup = updatePreferences?.CheckOnStartup() == true;
        _displayMode = displayModeStore.Load();
        _density = densityStore.Load();
        _widgetVisibility = new WidgetVisibilityController(() => IsVisible, ShowWidget, HideWidget);

        InitializeComponent();
        ApplyScrollBarPreference(_scrollBarStore.LoadHidden());
        _taskbarLabel.SetTimeFormatPreference(_timeFormat);
        ApplyDensity(repositionBottomEdge: false);
        WireEvents();
    }

    public bool StartsInTaskbarIndicatorMode =>
        _displayMode == WidgetDisplayMode.TaskbarIndicator && _sources.Preferences.SetupComplete;

    private void WireEvents()
    {
        Loaded += MainWindowOnLoaded;
        LocationChanged += (_, _) => QueuePageFit();
        DpiChanged += (_, _) => QueuePageFit();
        Deactivated += MainWindowOnDeactivated;
        PreviewMouseDown += (_, _) => WidgetActivityDots.DismissOutsideClick();
        Closing += MainWindowOnClosing;

        DetailedView.PluginSettingsRequested += (_, _) =>
        {
            ShowSettings();
            _settingsView?.ShowPluginPage();
        };
        WireSources();
        _updates.Changed += UpdatesOnChanged;
        _taskbarLabel.ToggleRequested += (_, _) => _widgetVisibility.Toggle();
        _taskbarLabel.RefreshRequested += (_, _) =>
            Dispatcher.BeginInvoke(() => _ = RefreshAsync(_sources.Preferences.Pinned));
        _taskbarLabel.SettingsRequested += (_, _) => Dispatcher.BeginInvoke(ShowSettings);
        _taskbarLabel.ActivityPreviewChanged += (_, _) =>
            Dispatcher.BeginInvoke(() =>
            {
                _isActivityPreviewEnabled = _taskbarLabel.IsActivityPreviewEnabled;
                ApplyActivityIndicatorState();
            });
        _taskbarLabel.UpdateCheckRequested += (_, _) =>
            Dispatcher.BeginInvoke(CheckForUpdates);
        _taskbarLabel.RestartRequested += (_, _) => Dispatcher.BeginInvoke(RestartApplication);
        _taskbarLabel.ExitRequested += (_, _) => Dispatcher.BeginInvoke(ExitApplication);

        _trayIcon.OpenRequested += (_, _) => Dispatcher.BeginInvoke(_widgetVisibility.Show);
        _trayIcon.RefreshRequested += (_, _) =>
            Dispatcher.BeginInvoke(() => _ = RefreshAsync(_sources.Preferences.Pinned));
        _trayIcon.SettingsRequested += (_, _) => Dispatcher.BeginInvoke(ShowSettings);
        _trayIcon.DesktopModeRequested += (_, _) =>
            Dispatcher.BeginInvoke(() => SetDisplayMode(WidgetDisplayMode.DesktopWidget));
        _trayIcon.TaskbarModeRequested += (_, _) =>
            Dispatcher.BeginInvoke(() => SetDisplayMode(WidgetDisplayMode.TaskbarIndicator));
        _trayIcon.UpdateCheckRequested += (_, _) =>
            Dispatcher.BeginInvoke(CheckForUpdates);
        _trayIcon.ExitRequested += (_, _) => Dispatcher.BeginInvoke(ExitApplication);
        _themeController.EffectiveThemeChanged += theme =>
            Dispatcher.BeginInvoke(() => _trayIcon.SetTheme(theme));
        _themeController.SystemThemeChanged += theme =>
            Dispatcher.BeginInvoke(() =>
            {
                _taskbarLabel.SetSystemTheme(theme);
                _trayIcon.SetSystemTheme(theme);
            });
    }

    private void MainWindowOnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindowOnLoaded;
        SystemParameters.StaticPropertyChanged += OnWorkAreaChanged;
        PositionNearWorkAreaEdge();
        _trayIcon.SetDisplayMode(_displayMode);
        _trayIcon.SetTheme(_themeController.EffectiveTheme);
        _taskbarLabel.SetSystemTheme(_themeController.SystemTheme);
        SetStartupRegistrationState(_startupRegistration.IsEnabled);
        if (_displayMode == WidgetDisplayMode.TaskbarIndicator)
        {
            _taskbarLabel.ShowLabel();
        }

        AttachCodex();
        _sources.Start();
        RenderSources();
        if (_sources.SettingsError && !_sources.Preferences.SetupComplete) SetupView.ShowError();
        if (_checkOnStartup)
        {
            _ = _updates.CheckAsync();
        }
    }

    private void ActivityPluginOnChanged() =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_shutdownStarted) return;
            if (_run is { } run)
                _settingsView?.RefreshSessionMonitoring(run.Activity.Starting, run.Activity.StartFailed);
            WidgetActivityDots.MetadataReader = _run?.Activity.Titles;
            ApplyActivityIndicatorState();
        });

    private void ApplyActivityIndicatorState()
    {
        IReadOnlyList<CodexSessionActivity> sessions = _isActivityPreviewEnabled && _run != null
            ? [new("preview", "preview", CodexTurnStatus.Running)]
            : _run?.Activity.Sessions ?? [];
        WidgetActivityDots.Update(sessions);
        _taskbarLabel.SetActivityState(sessions);
    }

    private void ApplyUsage(UsageWidgetViewModel model)
    {
        if (_run == null || ReferenceEquals(DataContext, model))
        {
            return;
        }

        DataContext = model;
        _settingsView?.SetFiveHourLimitAvailability(_run.Usage.FiveHourAvailable);
        _settingsView?.SetDisplayedLimitPreference(_run.Usage.DisplayedLimit);
        RefreshPinned();
        if (_run.Usage.IsSyncing)
        {
            return;
        }

        if (_run.Usage.IsLive && _settingsView is null && _viewing == QuotaSource.Codex)
        {
            if (_density == WidgetDensity.Detailed)
            {
                DetailedView.ScrollToTop();
            }
            else
            {
                ApplyDensity(repositionBottomEdge: true);
            }
        }
    }

    private void ApplyDensity(bool repositionBottomEdge, bool returningFromSettings = false)
    {
        if (_settingsView is not null)
        {
            return;
        }

        var workArea = IsLoaded
            ? WindowWorkAreaProvider.GetVerticalBoundsInDips(this)
            : (SystemParameters.WorkArea.Top, SystemParameters.WorkArea.Bottom);
        var bottom = IsLoaded ? Top + (returningFromSettings ? Height : ActualHeight) : workArea.Bottom;
        ResizeForPage(workArea, bottom, repositionBottomEdge && IsLoaded);

        ShowCurrentPage();
        DensityGlyphRotation.Angle = _density == WidgetDensity.Detailed ? 180d : 0d;
        DensityButton.ToolTip = _density == WidgetDensity.Detailed
            ? Strings.Get("Main_ShowCompact")
            : Strings.Get("Main_ShowDetails");

        if (_viewing == QuotaSource.Codex && _density == WidgetDensity.Detailed && !returningFromSettings)
        {
            DetailedView.ScrollToTop();
        }
    }

    private double CalculateCompactHeight()
    {
        if (!_sources.Preferences.SetupComplete) return 326d;
        if (!_sources.Preferences.HasAny) return 236d;
        var tabs = _sources.Preferences.BothEnabled ? 43d : 0d;
        if (_viewing == QuotaSource.Antigravity)
        {
            // Header, footer, border and shadow stay outside the scrollable area.
            // The extent excludes the viewport so collapsed groups can shrink the window.
            const double frame = 50 + 38 + 2 + 24;
            return Math.Clamp(Math.Ceiling(AgyView.ContentHeight) + frame + 4d, 216d, 560d) + tabs;
        }
        var additionalRows = Math.Max(0, (_run?.Usage.Current.GeneralLimits.Count ?? 0) - 1);
        return Math.Min(WidgetPageLayout.CompactMaximumHeight,
            CompactBaseHeight + additionalRows * CompactLimitRowHeight) + 10d + tabs;
    }

    private void SetDensity(WidgetDensity density)
    {
        if (_density == density)
        {
            return;
        }

        _density = density;
        _densityStore.Save(_density);
        RenderAntigravity();
        ApplyDensity(repositionBottomEdge: true);
    }

    private void PositionNearWorkAreaEdge()
    {
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - Width - 20 + WidgetSurface.Margin.Right;
        Top = Math.Max(workArea.Top, workArea.Bottom - Height - 20 + WidgetSurface.Margin.Bottom);
    }

    private void ShowWidget()
    {
        if (!IsVisible && _settingsView is null)
            ViewSource(_sources.Preferences.Pinned);
        Show();
        WindowState = WindowState.Normal;
        QueuePageFit();
        Activate();
        if (_settingsView is null && _density == WidgetDensity.Detailed)
        {
            DetailedView.ScrollToTop();
        }
    }

    private void HideWidget()
    {
        CloseSettings();
        Hide();
        _viewing = _sources.Preferences.Pinned;
        AgyView.ResetView();
    }

    private void ApplyScrollBarPreference(bool hidden)
    {
        AgyView.HideScrollBars = hidden;
        CompactView.HideScrollBars = hidden;
        DetailedView.HideScrollBars = hidden;
        WidgetActivityDots.HideScrollBars = hidden;
    }

    private void ShowSettings()
    {
        if (_settingsView is not null)
        {
            Activate();
            return;
        }

        var view = new SettingsView(
            _themeController.Preference,
            _density,
            _run?.Usage.DisplayedLimit ?? DisplayedLimitPreference.FiveHour,
            _run?.Usage.FiveHourAvailable == true,
            _startupRegistration.IsEnabled,
            _run?.Activity,
            _run?.Activity.Hooks,
            _run is null ? null : _codexLauncher,
            _run?.Plugins.Options ?? PluginOption.ForSource(QuotaSource.Antigravity),
            _themeController.AccentPalette,
            _languageController.Preference,
            _timeFormat,
            _sections.Current,
            DetailedView.HideScrollBars);
        view.ThemePreferenceChanged += _themeController.SetPreference;
        view.AccentPaletteChanged += _themeController.SetAccentPalette;
        view.WidgetDensityChanged += SetDensity;
        view.HideScrollBarsChanged += hidden =>
        {
            ApplyScrollBarPreference(hidden);
            _scrollBarStore.SaveHidden(hidden);
        };
        view.DisplayedLimitPreferenceChanged += value => ChangeSources(_sources.Preferences.PinCodex(value));
        view.SourcesChanged += ChangeSources;
        view.ChooseAgyRequested += ChooseAgy;
        view.RetryAgyRequested += () => _sources.Antigravity.Refresh();
        view.StartWithWindowsChanged += SetStartupRegistration;
        view.LanguagePreferenceChanged += SetLanguagePreference;
        view.TimeFormatPreferenceChanged += SetTimeFormatPreference;
        view.ShowModuleSaveFailure(_sections.SaveFailed);
        view.RetryModuleSaveRequested += () => view.ShowModuleSaveFailure(!_sections.RetrySave());
        view.SelectionChanged += selection =>
        {
            if (_run != null) _run.Plugins.Select(selection);
            else _sections.Select(selection);
            _sources.Antigravity.SetTokenModules(TokenModules.From(_sections.Current));
            RenderAntigravity();
            view.ShowModuleSaveFailure(_sections.SaveFailed);
        };
        view.AutoResetChanged += SetAutoReset;
        view.UpdateOnStartupChanged += SetUpdateOnStartup;
        view.UpdateRequested += HandleUpdateAction;
        view.UpdateChannelChanged += _updates.TrySelectChannel;
        view.UpdateTokenSubmitted += _updates.VerifyAndSaveAsync;
        view.UpdateTokenRemoved += _updates.TryRemoveToken;
        view.SetUpdateOnStartup(_checkOnStartup);

        _overviewScrollOffset = _density == WidgetDensity.Detailed ? DetailedView.VerticalOffset : 0;
        _settingsView = view;
        ShowSourceSettings();
        if (_run != null) view.RefreshSessionMonitoring(_run.Activity.Starting, _run.Activity.StartFailed);
        RefreshAutomationSettings();
        OverviewHeader.Visibility = Visibility.Collapsed;
        OverviewFooter.Visibility = Visibility.Collapsed;
        OverviewBody.Visibility = Visibility.Collapsed;
        SettingsHost.Content = view;
        SettingsPage.Visibility = Visibility.Visible;

        if (!IsVisible)
        {
            ShowWidget();
        }

        ResizeForPage(WindowWorkAreaProvider.GetVerticalBoundsInDips(this), Top + Height, reposition: true);
        SettingsBackButton.Focus();
    }

    private void CloseSettings()
    {
        if (_settingsView is null)
        {
            return;
        }

        _settingsView.CloseOpenPicker();
        _settingsView.ClearUpdateToken();
        _updates.CancelVerification();
        SettingsHost.Content = null;
        SettingsPage.Visibility = Visibility.Collapsed;
        _settingsView = null;
        OverviewBody.Visibility = Visibility.Visible;
        OverviewHeader.Visibility = Visibility.Visible;
        OverviewFooter.Visibility = Visibility.Visible;
        ApplyDensity(repositionBottomEdge: true, returningFromSettings: true);
        if (_viewing == QuotaSource.Codex && _density == WidgetDensity.Detailed)
        {
            DetailedView.RestoreVerticalOffset(_overviewScrollOffset);
        }
    }

    private void OnWorkAreaChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.WorkArea))
            Dispatcher.InvokeAsync(QueuePageFit);
    }

    // Coalesce WPF move and DPI notifications. Wait until the native drag has
    // finished so resizing cannot pull the window away from the pointer.
    private void QueuePageFit()
    {
        if (_fitQueued || _moving || _shutdownStarted || !IsVisible || !IsLoaded) return;
        _fitQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _fitQueued = false;
            if (_moving || _shutdownStarted || !IsVisible || !IsLoaded) return;
            ResizeForPage(WindowWorkAreaProvider.GetVerticalBoundsInDips(this), Top + Height, reposition: true);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void ResizeForPage((double Top, double Bottom) workArea, double bottom, bool reposition)
    {
        var detailed = _sources.Preferences.CodexEnabled && _viewing == QuotaSource.Codex &&
            _density == WidgetDensity.Detailed;
        var requestedHeight = WidgetPageLayout.RequestedHeight(workArea.Bottom - workArea.Top,
            CalculateCompactHeight(), detailed, _settingsView != null);
        var layout = WidgetPageLayout.Fit(workArea, bottom, requestedHeight);
        MinHeight = layout.Height;
        Height = layout.Height;
        if (reposition && Math.Abs(Top - layout.Top) > 0.01) Top = layout.Top;
    }

    private void SettingsBackButton_OnClick(object sender, RoutedEventArgs e) => ReturnToOverview();

    private void ReturnToOverview()
    {
        CloseSettings();
        SettingsButton.Focus();
    }

    private void MainWindow_OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && WidgetActivityDots.DismissList())
        {
            e.Handled = true;
            return;
        }
        if (_settingsView is null || e.Key != Key.Escape)
        {
            return;
        }

        e.Handled = true;
        if (!_settingsView.CloseOpenPicker())
        {
            ReturnToOverview();
        }
    }

    private void SetDisplayMode(WidgetDisplayMode mode)
    {
        _displayMode = mode;
        _displayModeStore.Save(mode);
        _trayIcon.SetDisplayMode(mode);

        if (mode == WidgetDisplayMode.DesktopWidget)
        {
            _isActivityPreviewEnabled = false;
            _taskbarLabel.ResetActivityPreview();
            ApplyActivityIndicatorState();
            _taskbarLabel.HideLabel();
            ShowWidget();
            return;
        }

        _taskbarLabel.ShowLabel();
        HideWidget();
    }

    private void SetStartupRegistration(bool enabled)
    {
        if (_startupRegistration.TrySetEnabled(enabled))
        {
            SetStartupRegistrationState(enabled);
            return;
        }

        SetStartupRegistrationState(_startupRegistration.IsEnabled);
        System.Windows.MessageBox.Show(
            this,
            Strings.Get("Main_StartupPreferenceError"),
            Strings.Get("App_Name"),
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private void SetStartupRegistrationState(bool enabled)
    {
        _settingsView?.SetStartWithWindowsEnabled(enabled);
    }

    private void RefreshAutomationSettings()
    {
        if (_run != null) _settingsView?.ShowAutoReset(_run.Automatic.Current, _timeFormat);
        ShowUpdateState();
    }

    private void AutoResetOnChanged(AutoResetState _) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_run != null && !_shutdownStarted) _settingsView?.ShowAutoReset(_run.Automatic.Current, _timeFormat);
        });

    private void SetAutoReset(bool enabled, AutoResetState observed)
    {
        if (_run is not { } run) return;
        if (enabled)
        {
            var confirmation = new RateLimitResetConfirmationWindow { Owner = this };
            if (confirmation.ShowDialog() != true)
            {
                _settingsView?.ShowAutoReset(run.Automatic.Current, _timeFormat);
                return;
            }
        }
        if (!run.Automatic.TrySetEnabled(enabled, observed))
        {
            System.Windows.MessageBox.Show(this, Strings.Get("AutoReset_SaveFailed"), Strings.Get("AutoReset_Title"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        _settingsView?.ShowAutoReset(run.Automatic.Current, _timeFormat);
    }

    private void SetUpdateOnStartup(bool enabled)
    {
        if (_updatePreferences?.TrySave(enabled) == false)
        {
            _settingsView?.SetUpdateOnStartup(_checkOnStartup);
            System.Windows.MessageBox.Show(this, Strings.Get("Update_SaveFailed"), Strings.Get("Update_Title"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _checkOnStartup = enabled;
    }

    private void CheckForUpdates()
    {
        ShowSettings();
        _settingsView?.ShowUpdatePage();
        if (_updates.Current.Phase != UpdatePhase.Available)
        {
            _ = _updates.CheckAsync();
        }
    }

    private void UpdatesOnChanged() => Dispatcher.BeginInvoke(ShowUpdateState);

    private void ShowUpdateState()
    {
        if (_shutdownStarted)
        {
            return;
        }
        var state = _updates.Current;
        _taskbarLabel.SetRestartEnabled(_closeState.CanRestart(state.Phase));
        if (state.Phase == UpdatePhase.Restarting)
        {
            ExitApplication();
            return;
        }
        var menuText = state.Phase switch
        {
            UpdatePhase.Available => Strings.Format("Update_Available", state.Release!.Version),
            UpdatePhase.Ready => Strings.Format("Update_Ready", state.Release!.Version),
            _ => Strings.Get("Tray_CheckUpdates")
        };
        if (_updateMenuText != menuText)
        {
            _updateMenuText = menuText;
            _taskbarLabel.SetUpdateMenuText(menuText);
            _trayIcon.SetUpdateMenuText(menuText);
        }
        _settingsView?.ShowUpdate(UpdateCardViewModel.Create(state, _updates.InstalledVersion,
            _updates.SourceName, _updates.CanInstall, _timeFormat));
    }

    private void HandleUpdateAction(UpdateAction action)
    {
        switch (action)
        {
            case UpdateAction.Check:
                _ = _updates.CheckAsync();
                break;
            case UpdateAction.Download:
                _ = _updates.DownloadAsync();
                break;
            case UpdateAction.Cancel:
                _updates.Cancel();
                break;
            case UpdateAction.Restart:
                _ = _updates.InstallAsync();
                break;
            case UpdateAction.Manual:
                if (!GitHubReleaseLauncher.TryOpenReleases())
                {
                    System.Windows.MessageBox.Show(this, Strings.Get("Main_UpdateOpenError"), Strings.Get("App_Name"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                break;
        }
    }

    private void SetLanguagePreference(LanguagePreference preference)
    {
        _languageController.SetPreference(preference);
        ApplyDensity(repositionBottomEdge: false);
        _run?.Usage.UpdateLanguage();
        _run?.Plugins.Replay();
        RenderSources();
        RefreshAutomationSettings();
    }

    private void SetTimeFormatPreference(TimeFormatPreference preference)
    {
        _taskbarLabel.SetTimeFormatPreference(preference);
        _timeFormat = preference;
        if (_run != null) _run.Usage.SetTimeFormat(preference);
        else _timeStore.Save(preference);
        RenderSources();
        RefreshAutomationSettings();
    }

    private void Widget_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed ||
            e.OriginalSource is not DependencyObject source ||
            FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(source) is not null ||
            FindAncestor<SessionActivityIndicator>(source) is not null ||
            FindAncestor<SourceSetupView>(source) is not null ||
            (_settingsView is not null && FindAncestor<SettingsView>(source) is not null))
        {
            return;
        }

        _moving = true;
        try { DragMove(); }
        finally
        {
            _moving = false;
            QueuePageFit();
        }
    }

    private static T? FindAncestor<T>(DependencyObject source) where T : DependencyObject
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T match)
            {
                return match;
            }
        }

        return null;
    }

    private async void RefreshButton_OnClick(object sender, RoutedEventArgs e) =>
        await RefreshAsync(_viewing);

    private Task RefreshAsync(QuotaSource source)
    {
        if (!_sources.Preferences.IsEnabled(source) || _shutdownStarted) return Task.CompletedTask;
        if (source == QuotaSource.Antigravity)
        {
            _sources.Antigravity.Refresh();
            return Task.CompletedTask;
        }
        _run?.Plugins.RequestRefresh();
        return _run?.Usage.RefreshAsync() ?? Task.CompletedTask;
    }

    private void DensityButton_OnClick(object sender, RoutedEventArgs e) =>
        SetDensity(
            _density == WidgetDensity.Compact
                ? WidgetDensity.Detailed
                : WidgetDensity.Compact);

    private void SettingsButton_OnClick(object sender, RoutedEventArgs e) => ShowSettings();

    private void HideButton_OnClick(object sender, RoutedEventArgs e) =>
        SetDisplayMode(WidgetDisplayMode.TaskbarIndicator);

    private void MainWindowOnDeactivated(object? sender, EventArgs e)
    {
        WidgetActivityDots.DismissList();
        if (_displayMode == WidgetDisplayMode.TaskbarIndicator)
        {
            _widgetVisibility.HideOnDeactivated(
                _taskbarLabel.IsPointerOver,
                ownedDialogOpen: _settingsView is not null || _run?.Plugins.HasOpenDialog == true || _sourceDialogOpen);
        }
    }

    private void ExitApplication()
    {
        if (_shutdownStarted)
        {
            return;
        }
        _closeState.RequestExplicitExit();
        Close();
    }

    private void RestartApplication()
    {
        if (_closeState.TryRequestRestart(_updates.Current.Phase))
        {
            Close();
        }
    }

    private void MainWindowOnClosing(object? sender, CancelEventArgs e)
    {
        var closeAction = _closeState.GetCloseAction();
        if (closeAction == MainWindowCloseAction.MinimizeToTaskbar)
        {
            e.Cancel = true;
            SetDisplayMode(WidgetDisplayMode.TaskbarIndicator);
            return;
        }

        if (_shutdownStarted)
        {
            return;
        }

        _shutdownStarted = true;
        SystemParameters.StaticPropertyChanged -= OnWorkAreaChanged;
        _taskbarLabel.HideLabel();
        _taskbarLabel.CloseLabel();
        DetachCodex();
        _sources.Antigravity.Changed -= AntigravityOnChanged;
        _updates.Changed -= UpdatesOnChanged;
        if (closeAction is MainWindowCloseAction.CloseAndShutdownApplication or MainWindowCloseAction.RestartApplication)
        {
            System.Windows.Application.Current.Shutdown();
        }
    }
}
