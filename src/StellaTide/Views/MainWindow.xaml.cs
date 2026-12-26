using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using StellaTide.Application;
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

    private readonly UsagePresenter _usage;
    private readonly DetailedPluginCatalog _plugins;
    private readonly IDisposable _quotaSubscription;
    private readonly WindowsSessionActivityPlugin _sessionActivity;
    private readonly ICodexLauncher _codexLauncher;
    private readonly DisplayModeStore _displayModeStore;
    private readonly WidgetDensityStore _densityStore;
    private readonly ScrollBarPreferenceStore _scrollBarStore;
    private readonly StartupRegistrationService _startupRegistration;
    private readonly TrayIconService _trayIcon;
    private readonly AppThemeController _themeController;
    private readonly AppLanguageController _languageController;
    private readonly AutoResetService _autoReset;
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
        UsagePresenter usage,
        DetailedPluginCatalog plugins,
        WindowsSessionActivityPlugin sessionActivity,
        ICodexLauncher codexLauncher,
        DisplayModeStore displayModeStore,
        WidgetDensityStore densityStore,
        ScrollBarPreferenceStore scrollBarStore,
        StartupRegistrationService startupRegistration,
        TrayIconService trayIcon,
        AppThemeController themeController,
        AppLanguageController languageController,
        AutoResetService autoReset,
        UpdateService updates,
        UpdatePreferenceStore? updatePreferences)
    {
        _closeState = closeState;
        _usage = usage;
        _plugins = plugins;
        _sessionActivity = sessionActivity;
        _codexLauncher = codexLauncher;
        _displayModeStore = displayModeStore;
        _densityStore = densityStore;
        _scrollBarStore = scrollBarStore;
        _startupRegistration = startupRegistration;
        _trayIcon = trayIcon;
        _themeController = themeController;
        _languageController = languageController;
        _autoReset = autoReset;
        _updates = updates;
        _updatePreferences = updatePreferences;
        _checkOnStartup = updatePreferences?.CheckOnStartup() == true;
        _displayMode = displayModeStore.Load();
        _density = densityStore.Load();
        _widgetVisibility = new WidgetVisibilityController(() => IsVisible, ShowWidget, HideWidget);

        InitializeComponent();
        WidgetActivityDots.MetadataReader = _sessionActivity.Titles;
        ApplyScrollBarPreference(_scrollBarStore.LoadHidden());
        _taskbarLabel.SetTimeFormatPreference(_usage.TimeFormat);
        DataContext = _usage.Current;
        _quotaSubscription = _usage.Quota.Subscribe(ApplyUsage);
        ApplyDensity(repositionBottomEdge: false);
        WireEvents();
    }

    public bool StartsInTaskbarIndicatorMode => _displayMode == WidgetDisplayMode.TaskbarIndicator;

    private void WireEvents()
    {
        Loaded += MainWindowOnLoaded;
        LocationChanged += (_, _) => QueuePageFit();
        DpiChanged += (_, _) => QueuePageFit();
        Deactivated += MainWindowOnDeactivated;
        Closing += MainWindowOnClosing;

        DetailedView.PluginSettingsRequested += (_, _) =>
        {
            ShowSettings();
            _settingsView?.ShowPluginPage();
        };
        _sessionActivity.Changed += ActivityPluginOnChanged;
        _autoReset.Changed += AutoResetOnChanged;
        _updates.Changed += UpdatesOnChanged;
        _taskbarLabel.ToggleRequested += (_, _) => _widgetVisibility.Toggle();
        _taskbarLabel.RefreshRequested += (_, _) =>
            Dispatcher.BeginInvoke(() => _ = RefreshAsync());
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
            Dispatcher.BeginInvoke(() => _ = RefreshAsync());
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

    private async void MainWindowOnLoaded(object sender, RoutedEventArgs e)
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

        DetailedView.Attach(_plugins);
        if (_checkOnStartup)
        {
            _ = _updates.CheckAsync();
        }
        await _usage.StartAsync();
    }

    private void ActivityPluginOnChanged() =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_shutdownStarted) return;
            _settingsView?.RefreshSessionMonitoring(_sessionActivity.Starting, _sessionActivity.StartFailed);
            WidgetActivityDots.MetadataReader = _sessionActivity.Titles;
            ApplyActivityIndicatorState();
        });

    private void ApplyActivityIndicatorState()
    {
        IReadOnlyList<CodexSessionActivity> sessions = _isActivityPreviewEnabled
            ? [new("preview", "preview", CodexTurnStatus.Running)]
            : _sessionActivity.Sessions;
        WidgetActivityDots.Update(sessions);
        _taskbarLabel.SetActivityState(sessions);
    }

    private void ApplyUsage(UsageWidgetViewModel model)
    {
        if (ReferenceEquals(DataContext, model))
        {
            return;
        }

        DataContext = model;
        _settingsView?.SetFiveHourLimitAvailability(_usage.FiveHourAvailable);
        _settingsView?.SetDisplayedLimitPreference(_usage.DisplayedLimit);
        if (_usage.IsSyncing)
        {
            return;
        }

        _trayIcon.UpdateUsage(model.HeadlineRemainingPercent);
        _taskbarLabel.UpdateUsage(_usage.TaskbarLabel, model.HeadlineRemainingPercent, model.HeadlineResetsAt);
        if (_usage.IsLive && _settingsView is null)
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

        CompactView.Visibility = _density == WidgetDensity.Compact
            ? Visibility.Visible
            : Visibility.Collapsed;
        DetailedView.Visibility = _density == WidgetDensity.Detailed
            ? Visibility.Visible
            : Visibility.Collapsed;
        DensityGlyphRotation.Angle = _density == WidgetDensity.Detailed ? 180d : 0d;
        DensityButton.ToolTip = _density == WidgetDensity.Detailed
            ? Strings.Get("Main_ShowCompact")
            : Strings.Get("Main_ShowDetails");

        if (_density == WidgetDensity.Detailed && !returningFromSettings)
        {
            DetailedView.ScrollToTop();
        }
    }

    private double CalculateCompactHeight()
    {
        var additionalRows = Math.Max(0, _usage.Current.GeneralLimits.Count - 1);
        return Math.Min(
            WidgetPageLayout.CompactMaximumHeight,
            CompactBaseHeight + additionalRows * CompactLimitRowHeight);
    }

    private void SetDensity(WidgetDensity density)
    {
        if (_density == density)
        {
            return;
        }

        _density = density;
        _densityStore.Save(_density);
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
    }

    private void ApplyScrollBarPreference(bool hidden)
    {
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
            _usage.DisplayedLimit,
            _usage.FiveHourAvailable,
            _startupRegistration.IsEnabled,
            _sessionActivity,
            _sessionActivity.Hooks,
            _codexLauncher,
            _plugins.Options,
            _themeController.AccentPalette,
            _languageController.Preference,
            _usage.TimeFormat,
            _plugins.Selection,
            DetailedView.HideScrollBars);
        view.ThemePreferenceChanged += _themeController.SetPreference;
        view.AccentPaletteChanged += _themeController.SetAccentPalette;
        view.WidgetDensityChanged += SetDensity;
        view.HideScrollBarsChanged += hidden =>
        {
            ApplyScrollBarPreference(hidden);
            _scrollBarStore.SaveHidden(hidden);
        };
        view.DisplayedLimitPreferenceChanged += _usage.SetDisplayedLimit;
        view.StartWithWindowsChanged += SetStartupRegistration;
        view.LanguagePreferenceChanged += SetLanguagePreference;
        view.TimeFormatPreferenceChanged += SetTimeFormatPreference;
        view.SelectionChanged += _plugins.Select;
        view.AutoResetChanged += SetAutoReset;
        view.UpdateOnStartupChanged += SetUpdateOnStartup;
        view.UpdateRequested += HandleUpdateAction;
        view.UpdateChannelChanged += _updates.TrySelectChannel;
        view.UpdateTokenSubmitted += _updates.VerifyAndSaveAsync;
        view.UpdateTokenRemoved += _updates.TryRemoveToken;
        view.SetUpdateOnStartup(_checkOnStartup);

        _overviewScrollOffset = _density == WidgetDensity.Detailed ? DetailedView.VerticalOffset : 0;
        _settingsView = view;
        view.RefreshSessionMonitoring(_sessionActivity.Starting, _sessionActivity.StartFailed);
        RefreshAutomationSettings();
        OverviewHeader.Visibility = Visibility.Collapsed;
        OverviewFooter.Visibility = Visibility.Collapsed;
        CompactView.Visibility = Visibility.Collapsed;
        DetailedView.Visibility = Visibility.Collapsed;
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
        OverviewHeader.Visibility = Visibility.Visible;
        OverviewFooter.Visibility = Visibility.Visible;
        ApplyDensity(repositionBottomEdge: true, returningFromSettings: true);
        if (_density == WidgetDensity.Detailed)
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
        var requestedHeight = WidgetPageLayout.RequestedHeight(workArea.Bottom - workArea.Top,
            CalculateCompactHeight(), _density == WidgetDensity.Detailed, _settingsView != null);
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
        _settingsView?.ShowAutoReset(_autoReset.Current, _usage.TimeFormat);
        ShowUpdateState();
    }

    private void AutoResetOnChanged(AutoResetState _) =>
        Dispatcher.BeginInvoke(() => _settingsView?.ShowAutoReset(_autoReset.Current, _usage.TimeFormat));

    private void SetAutoReset(bool enabled, AutoResetState observed)
    {
        if (enabled)
        {
            var confirmation = new RateLimitResetConfirmationWindow { Owner = this };
            if (confirmation.ShowDialog() != true)
            {
                _settingsView?.ShowAutoReset(_autoReset.Current, _usage.TimeFormat);
                return;
            }
        }
        if (!_autoReset.TrySetEnabled(enabled, observed))
        {
            System.Windows.MessageBox.Show(this, Strings.Get("AutoReset_SaveFailed"), Strings.Get("AutoReset_Title"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        _settingsView?.ShowAutoReset(_autoReset.Current, _usage.TimeFormat);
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
            _updates.SourceName, _updates.CanInstall, _usage.TimeFormat));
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
        _usage.UpdateLanguage();
        _plugins.Replay();
        RefreshAutomationSettings();
    }

    private void SetTimeFormatPreference(TimeFormatPreference preference)
    {
        _taskbarLabel.SetTimeFormatPreference(preference);
        _usage.SetTimeFormat(preference);
        RefreshAutomationSettings();
    }

    private void Widget_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed ||
            e.OriginalSource is not DependencyObject source ||
            FindAncestor<System.Windows.Controls.Button>(source) is not null ||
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
        await RefreshAsync();

    private Task RefreshAsync()
    {
        _plugins.RequestRefresh();
        return _usage.RefreshAsync();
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
        if (_displayMode == WidgetDisplayMode.TaskbarIndicator)
        {
            _widgetVisibility.HideOnDeactivated(
                _taskbarLabel.IsPointerOver,
                ownedDialogOpen: _settingsView is not null || _plugins.HasOpenDialog);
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
        _quotaSubscription.Dispose();
        DetailedView.Detach();
        _sessionActivity.Changed -= ActivityPluginOnChanged;
        _autoReset.Changed -= AutoResetOnChanged;
        _updates.Changed -= UpdatesOnChanged;
        if (closeAction is MainWindowCloseAction.CloseAndShutdownApplication or MainWindowCloseAction.RestartApplication)
        {
            System.Windows.Application.Current.Shutdown();
        }
    }
}
