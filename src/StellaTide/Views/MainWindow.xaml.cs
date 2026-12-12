using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using StellaTide.Application;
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
    private const double CompactMaximumHeight = 292d;
    private const double DetailedHeight = 620d;
    private const double SettingsMinimumHeight = 520d;

    private readonly UsagePresenter _usage;
    private readonly DetailedPluginCatalog _plugins;
    private readonly IDisposable _quotaSubscription;
    private readonly CodexActivityMonitor _activityMonitor;
    private readonly IActivityHookSetupService _activityHookSetupService;
    private readonly ICodexLauncher _codexLauncher;
    private readonly DisplayModeStore _displayModeStore;
    private readonly WidgetDensityStore _densityStore;
    private readonly StartupRegistrationService _startupRegistration;
    private readonly TrayIconService _trayIcon;
    private readonly AppThemeController _themeController;
    private readonly AppLanguageController _languageController;
    private readonly TaskbarLabelWindow _taskbarLabel = new();
    private readonly WidgetVisibilityController _widgetVisibility;
    private readonly MainWindowCloseState _closeState = new();
    private SettingsView? _settingsView;
    private double _overviewScrollOffset;
    private WidgetDisplayMode _displayMode;
    private WidgetDensity _density;
    private bool _isRealActivityActive;
    private bool _isActivityUncertain;
    private bool _isActivityPreviewEnabled;
    private bool _shutdownStarted;

    internal MainWindow(
        UsagePresenter usage,
        DetailedPluginCatalog plugins,
        CodexActivityMonitor activityMonitor,
        IActivityHookSetupService activityHookSetupService,
        ICodexLauncher codexLauncher,
        DisplayModeStore displayModeStore,
        WidgetDensityStore densityStore,
        StartupRegistrationService startupRegistration,
        TrayIconService trayIcon,
        AppThemeController themeController,
        AppLanguageController languageController)
    {
        _usage = usage;
        _plugins = plugins;
        _activityMonitor = activityMonitor;
        _activityHookSetupService = activityHookSetupService;
        _codexLauncher = codexLauncher;
        _displayModeStore = displayModeStore;
        _densityStore = densityStore;
        _startupRegistration = startupRegistration;
        _trayIcon = trayIcon;
        _themeController = themeController;
        _languageController = languageController;
        _displayMode = displayModeStore.Load();
        _density = densityStore.Load();
        _widgetVisibility = new WidgetVisibilityController(() => IsVisible, ShowWidget, HideWidget);

        InitializeComponent();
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
        Deactivated += MainWindowOnDeactivated;
        Closing += MainWindowOnClosing;

        DetailedView.PluginSettingsRequested += (_, _) =>
        {
            ShowSettings();
            _settingsView?.ShowPluginPage();
        };
        _activityMonitor.ActivityChanged += ActivityMonitorOnActivityChanged;
        _activityMonitor.ActivityUncertainChanged += ActivityMonitorOnUncertaintyChanged;
        _taskbarLabel.OpenRequested += (_, _) =>
            Dispatcher.BeginInvoke(_widgetVisibility.Show, DispatcherPriority.ApplicationIdle);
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
        _taskbarLabel.DesktopModeRequested += (_, _) =>
            Dispatcher.BeginInvoke(() => SetDisplayMode(WidgetDisplayMode.DesktopWidget));
        _taskbarLabel.UpdateCheckRequested += (_, _) =>
            Dispatcher.BeginInvoke(CheckForUpdates);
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
        await _usage.StartAsync();
    }

    private void ActivityMonitorOnActivityChanged(bool isActive) =>
        Dispatcher.BeginInvoke(() =>
        {
            _isRealActivityActive = isActive;
            ApplyActivityIndicatorState();
        });

    private void ApplyActivityIndicatorState()
    {
        var uncertain = _isActivityUncertain && !_isActivityPreviewEnabled;
        var isActive = (_isRealActivityActive && !uncertain) || _isActivityPreviewEnabled;
        WidgetActivityDots.Opacity = uncertain ? 0.4 : 1;
        WidgetActivityDots.ShowIdleDot = uncertain;
        WidgetActivityDots.ToolTip = uncertain ? Strings.Get("Activity_Uncertain") : Strings.Get("Main_ActivityRunning");
        WidgetActivityDots.IsActive = isActive;
        _taskbarLabel.SetActivityState(isActive, uncertain);
    }

    private void ActivityMonitorOnUncertaintyChanged(bool uncertain) => Dispatcher.BeginInvoke(() =>
    {
        _isActivityUncertain = uncertain;
        ApplyActivityIndicatorState();
    });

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

        var previousBottom = IsLoaded ? Top + ActualHeight : 0d;
        var workArea = SystemParameters.WorkArea;
        var desiredHeight = _density == WidgetDensity.Detailed
            ? Math.Min(DetailedHeight, Math.Max(CompactMaximumHeight, workArea.Height - 40d))
            : CalculateCompactHeight();

        if (returningFromSettings)
        {
            ResizeForPage(desiredHeight);
        }
        else
        {
            MinHeight = desiredHeight;
            Height = desiredHeight;
            if (repositionBottomEdge && IsLoaded)
            {
                Top = Math.Clamp(previousBottom - desiredHeight, workArea.Top, workArea.Bottom - desiredHeight);
            }
        }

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
            CompactMaximumHeight,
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
        Top = workArea.Bottom - Height - 20 + WidgetSurface.Margin.Bottom;
    }

    private void ShowWidget()
    {
        Show();
        WindowState = WindowState.Normal;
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
            _activityHookSetupService,
            _codexLauncher,
            _plugins.Options,
            _themeController.AccentPalette,
            _languageController.Preference,
            _usage.TimeFormat,
            _plugins.Selection);
        view.ThemePreferenceChanged += _themeController.SetPreference;
        view.AccentPaletteChanged += _themeController.SetAccentPalette;
        view.WidgetDensityChanged += SetDensity;
        view.DisplayedLimitPreferenceChanged += _usage.SetDisplayedLimit;
        view.StartWithWindowsChanged += SetStartupRegistration;
        view.LanguagePreferenceChanged += SetLanguagePreference;
        view.TimeFormatPreferenceChanged += SetTimeFormatPreference;
        view.SelectionChanged += _plugins.Select;

        _overviewScrollOffset = _density == WidgetDensity.Detailed ? DetailedView.VerticalOffset : 0;
        _settingsView = view;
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

        ResizeForPage(Math.Max(SettingsMinimumHeight, Height));
        SettingsBackButton.Focus();
    }

    private void CloseSettings()
    {
        if (_settingsView is null)
        {
            return;
        }

        _settingsView.CloseOpenPicker();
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

    private void ResizeForPage(double requestedHeight)
    {
        var bottom = Top + Height;
        var workArea = WindowWorkAreaProvider.GetVerticalBoundsInDips(this);
        var height = Math.Min(requestedHeight, workArea.Bottom - workArea.Top);
        MinHeight = height;
        Height = height;
        Top = Math.Clamp(bottom - height, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - height));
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
        if (_startupRegistration.IsEnabled == enabled)
        {
            return;
        }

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

    private static void CheckForUpdates()
    {
        if (GitHubReleaseLauncher.TryOpenReleases())
        {
            return;
        }

        System.Windows.MessageBox.Show(
            Strings.Get("Main_UpdateOpenError"),
            Strings.Get("App_Name"),
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private void SetLanguagePreference(LanguagePreference preference)
    {
        _languageController.SetPreference(preference);
        ApplyDensity(repositionBottomEdge: false);
        _usage.UpdateLanguage();
        _plugins.Replay();
    }

    private void SetTimeFormatPreference(TimeFormatPreference preference)
    {
        _taskbarLabel.SetTimeFormatPreference(preference);
        _usage.SetTimeFormat(preference);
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

        DragMove();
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
        _closeState.RequestExplicitExit();
        Close();
    }

    internal void NotifySessionEnding() => _closeState.NotifySessionEnding();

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
        _taskbarLabel.HideLabel();
        _taskbarLabel.CloseLabel();
        _quotaSubscription.Dispose();
        DetailedView.Detach();
        _activityMonitor.ActivityChanged -= ActivityMonitorOnActivityChanged;
        _activityMonitor.ActivityUncertainChanged -= ActivityMonitorOnUncertaintyChanged;
        if (closeAction == MainWindowCloseAction.CloseAndShutdownApplication)
        {
            System.Windows.Application.Current.Shutdown();
        }
    }
}
