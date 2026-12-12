using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CodexUsageWidget.Application;
using CodexUsageWidget.Domain;
using CodexUsageWidget.Infrastructure.Settings;
using CodexUsageWidget.Infrastructure.Windows;
using CodexUsageWidget.Localization;
using CodexUsageWidget.Views.Controls;
using CodexUsageWidget.Views.ViewModels;

namespace CodexUsageWidget.Views;

public partial class MainWindow : Window
{
    private const double CompactBaseHeight = 236d;
    private const double CompactLimitRowHeight = 56d;
    private const double CompactMaximumHeight = 292d;
    private const double DetailedHeight = 620d;
    private const double SettingsMinimumHeight = 520d;

    private readonly UsageMonitor _usageMonitor;
    private readonly TokenActivityMonitor? _tokenActivityMonitor;
    private readonly RateLimitResetUseCase _resetUseCase;
    private readonly CodexActivityMonitor _activityMonitor;
    private readonly IActivityHookSetupService _activityHookSetupService;
    private readonly ICodexLauncher _codexLauncher;
    private readonly DisplayModeStore _displayModeStore;
    private readonly WidgetDensityStore _densityStore;
    private readonly DisplayedLimitPreferenceStore _displayedLimitPreferenceStore;
    private readonly TimeFormatPreferenceStore _timeFormatPreferenceStore;
    private readonly DetailedViewSectionsStore _detailedSectionsStore;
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
    private DisplayedLimitPreference _displayedLimitPreference;
    private TimeFormatPreference _timeFormatPreference;
    private DetailedViewSections _enabledDetailedSections;
    private UsageSnapshot? _latestSnapshot;
    private TokenActivitySummary? _latestTokenActivity;
    private string? _latestRefreshError;
    private UsageWidgetViewModel _viewModel = UsageWidgetViewModel.Loading();
    private bool _isRealActivityActive;
    private bool _isActivityUncertain;
    private bool _isActivityPreviewEnabled;
    private bool _isResetDialogOpen;
    private bool _resetUsePending;
    private bool _shutdownStarted;

    public MainWindow(
        UsageMonitor usageMonitor,
        RateLimitResetUseCase resetUseCase,
        CodexActivityMonitor activityMonitor,
        IActivityHookSetupService activityHookSetupService,
        ICodexLauncher codexLauncher,
        DisplayModeStore displayModeStore,
        WidgetDensityStore densityStore,
        DisplayedLimitPreferenceStore displayedLimitPreferenceStore,
        StartupRegistrationService startupRegistration,
        TrayIconService trayIcon,
        AppThemeController themeController,
        AppLanguageController languageController,
        TimeFormatPreferenceStore timeFormatPreferenceStore,
        DetailedViewSectionsStore detailedSectionsStore,
        TokenActivityMonitor? tokenActivityMonitor = null)
    {
        _usageMonitor = usageMonitor;
        _tokenActivityMonitor = tokenActivityMonitor;
        _resetUseCase = resetUseCase;
        _activityMonitor = activityMonitor;
        _activityHookSetupService = activityHookSetupService;
        _codexLauncher = codexLauncher;
        _displayModeStore = displayModeStore;
        _densityStore = densityStore;
        _displayedLimitPreferenceStore = displayedLimitPreferenceStore;
        _startupRegistration = startupRegistration;
        _trayIcon = trayIcon;
        _themeController = themeController;
        _languageController = languageController;
        _timeFormatPreferenceStore = timeFormatPreferenceStore;
        _detailedSectionsStore = detailedSectionsStore;
        _displayMode = displayModeStore.Load();
        _density = densityStore.Load();
        _displayedLimitPreference = displayedLimitPreferenceStore.Load();
        _timeFormatPreference = timeFormatPreferenceStore.Load();
        _enabledDetailedSections = _detailedSectionsStore.Load();
        _widgetVisibility = new WidgetVisibilityController(() => IsVisible, ShowWidget, HideWidget);

        InitializeComponent();
        _taskbarLabel.SetTimeFormatPreference(_timeFormatPreference);
        DataContext = _viewModel;
        DetailedView.SetEnabledSections(_enabledDetailedSections);
        ApplyDensity(repositionBottomEdge: false);
        WireEvents();
    }

    public bool StartsInTaskbarIndicatorMode => _displayMode == WidgetDisplayMode.TaskbarIndicator;

    private void WireEvents()
    {
        Loaded += MainWindowOnLoaded;
        Deactivated += MainWindowOnDeactivated;
        Closing += MainWindowOnClosing;

        _usageMonitor.RefreshStarted += UsageMonitorOnRefreshStarted;
        _usageMonitor.SnapshotUpdated += UsageMonitorOnSnapshotUpdated;
        _usageMonitor.RefreshFailed += UsageMonitorOnRefreshFailed;
        if (_tokenActivityMonitor is not null)
        {
            _tokenActivityMonitor.Updated += TokenActivityMonitorOnUpdated;
        }
        DetailedView.ResetUseRequested += DetailedViewOnResetUseRequested;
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
        PositionNearWorkAreaEdge();
        _trayIcon.SetDisplayMode(_displayMode);
        _trayIcon.SetTheme(_themeController.EffectiveTheme);
        _taskbarLabel.SetSystemTheme(_themeController.SystemTheme);
        SetDisplayedLimitPreferenceState(_displayedLimitPreference);
        SetStartupRegistrationState(_startupRegistration.IsEnabled);
        if (_displayMode == WidgetDisplayMode.TaskbarIndicator)
        {
            _taskbarLabel.ShowLabel();
        }

        _tokenActivityMonitor?.SetEnabled(_enabledDetailedSections.HasFlag(DetailedViewSections.TokenActivity));
        await _usageMonitor.StartAsync();
    }

    private void UsageMonitorOnRefreshStarted() =>
        Dispatcher.BeginInvoke(() => SetViewModel(_viewModel.Syncing()));

    private void UsageMonitorOnSnapshotUpdated(UsageSnapshot snapshot) =>
        Dispatcher.BeginInvoke(() =>
        {
            _latestRefreshError = null;
            RenderSnapshot(snapshot);
        });

    private void UsageMonitorOnRefreshFailed(string message) =>
        Dispatcher.BeginInvoke(() => RenderError(message));

    private void TokenActivityMonitorOnUpdated(TokenActivitySummary? activity) =>
        Dispatcher.BeginInvoke(() =>
        {
            _latestTokenActivity = activity;
            SetViewModel(_viewModel);
        });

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

    private void RenderSnapshot(UsageSnapshot snapshot)
    {
        _latestSnapshot = snapshot;
        var displayedWindow = ResolveDisplayedWindow(snapshot);
        var nextViewModel = UsageWidgetViewModel.FromSnapshot(
            snapshot,
            displayedWindow,
            _timeFormatPreference);
        SetViewModel(_latestRefreshError is { } error ? nextViewModel.Stale(error) : nextViewModel);
        if (_density == WidgetDensity.Detailed)
        {
            if (_settingsView is null)
            {
                DetailedView.ScrollToTop();
            }
        }
        else
        {
            ApplyDensity(repositionBottomEdge: true);
        }

        _trayIcon.UpdateUsage(displayedWindow?.RemainingPercent);
        _taskbarLabel.UpdateUsage(
            _latestRefreshError is null ? displayedWindow?.Label : Strings.Get("Status_Stale"),
            displayedWindow?.RemainingPercent,
            displayedWindow?.ResetsAt);
    }

    private void RenderError(string message)
    {
        _latestRefreshError = message;
        if (_latestSnapshot is { } snapshot)
        {
            SetViewModel(UsageWidgetViewModel.FromSnapshot(snapshot, ResolveDisplayedWindow(snapshot), _timeFormatPreference).Stale(message));
            _taskbarLabel.UpdateUsage(Strings.Get("Status_Stale"), _viewModel.HeadlineRemainingPercent, _viewModel.HeadlineResetsAt);
            return;
        }
        SetViewModel(UsageWidgetViewModel.Error(message));
        _trayIcon.UpdateUsage(null);
        _taskbarLabel.UpdateUsage(null, null, null);
    }

    private void SetDisplayedLimitPreference(DisplayedLimitPreference preference)
    {
        _displayedLimitPreference = preference;
        _displayedLimitPreferenceStore.Save(preference);
        SetDisplayedLimitPreferenceState(preference);

        if (_latestSnapshot is { } snapshot)
        {
            RenderSnapshot(snapshot);
        }
    }

    private void SetDisplayedLimitPreferenceState(DisplayedLimitPreference preference)
    {
        _settingsView?.SetDisplayedLimitPreference(preference);
    }

    private UsageWindow? ResolveDisplayedWindow(UsageSnapshot snapshot)
    {
        var fiveHourAvailable = DisplayedUsageSelector.IsAvailable(
            snapshot,
            DisplayedLimitPreference.FiveHour);
        _settingsView?.SetFiveHourLimitAvailability(fiveHourAvailable);

        var resolvedPreference = DisplayedUsageSelector.ResolvePreference(
            snapshot,
            _displayedLimitPreference);
        if (resolvedPreference != _displayedLimitPreference)
        {
            _displayedLimitPreference = resolvedPreference;
            _displayedLimitPreferenceStore.Save(resolvedPreference);
            SetDisplayedLimitPreferenceState(resolvedPreference);
        }

        return DisplayedUsageSelector.Select(snapshot, _displayedLimitPreference);
    }

    private void SetViewModel(UsageWidgetViewModel viewModel)
    {
        _viewModel = _tokenActivityMonitor is null ? viewModel : viewModel.WithTokenActivity(_latestTokenActivity);
        DataContext = _viewModel;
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
        var additionalRows = Math.Max(0, _viewModel.GeneralLimits.Count - 1);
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

        var fiveHourLimitAvailable = _latestSnapshot is { } snapshot &&
            DisplayedUsageSelector.IsAvailable(snapshot, DisplayedLimitPreference.FiveHour);
        var view = new SettingsView(
            _themeController.Preference,
            _density,
            _displayedLimitPreference,
            fiveHourLimitAvailable,
            _startupRegistration.IsEnabled,
            _activityHookSetupService,
            _codexLauncher,
            _themeController.AccentPalette,
            _languageController.Preference,
            _timeFormatPreference,
            _enabledDetailedSections);
        view.ThemePreferenceChanged += _themeController.SetPreference;
        view.AccentPaletteChanged += _themeController.SetAccentPalette;
        view.WidgetDensityChanged += SetDensity;
        view.DisplayedLimitPreferenceChanged += SetDisplayedLimitPreference;
        view.StartWithWindowsChanged += SetStartupRegistration;
        view.LanguagePreferenceChanged += SetLanguagePreference;
        view.TimeFormatPreferenceChanged += SetTimeFormatPreference;
        view.DetailedSectionsChanged += SetDetailedSections;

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

    private void SetDetailedSections(DetailedViewSections sections)
    {
        _enabledDetailedSections = sections;
        _detailedSectionsStore.Save(sections);
        DetailedView.SetEnabledSections(sections);
        _tokenActivityMonitor?.SetEnabled(sections.HasFlag(DetailedViewSections.TokenActivity));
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
        if (_latestSnapshot is { } snapshot)
        {
            RenderSnapshot(snapshot);
            return;
        }

        SetViewModel(UsageWidgetViewModel.Loading());
        _ = _usageMonitor.RefreshAsync();
    }

    private void SetTimeFormatPreference(TimeFormatPreference preference)
    {
        _timeFormatPreference = preference;
        _timeFormatPreferenceStore.Save(preference);
        _taskbarLabel.SetTimeFormatPreference(preference);
        if (_latestSnapshot is { } snapshot)
        {
            RenderSnapshot(snapshot);
        }
    }

    private async void DetailedViewOnResetUseRequested(
        object? sender,
        Controls.RateLimitResetRequestedEventArgs e)
    {
        if (_resetUsePending)
        {
            return;
        }

        if (!ShowResetConfirmation(e.Credit))
        {
            return;
        }

        _resetUsePending = true;
        DetailedView.SetResetUsePending(pending: true);
        try
        {
            var result = await _resetUseCase.UseAsync(e.Credit.CreditId);
            if (result.Status is RateLimitResetUseStatus.NothingToReset)
            {
                ShowResetMessage(
                    Strings.Get("Usage_ResetNothingToReset"),
                    MessageBoxImage.Information);
            }
            else if (result.Status is RateLimitResetUseStatus.NoCredit)
            {
                ShowResetMessage(
                    Strings.Get("Usage_ResetNoCredit"),
                    MessageBoxImage.Warning);
            }
            else if (result.Status is RateLimitResetUseStatus.TimedOut)
            {
                ShowResetMessage(
                    Strings.Get("Error_ResponseTimeout"),
                    MessageBoxImage.Warning);
            }
            else if (result.Status is RateLimitResetUseStatus.Failed)
            {
                ShowResetMessage(
                    Strings.Format(
                        "Usage_ResetFailure",
                        result.ErrorMessage ?? string.Empty),
                    MessageBoxImage.Warning);
            }
        }
        finally
        {
            _resetUsePending = false;
            DetailedView.SetResetUsePending(pending: false);
        }
    }

    private bool ShowResetConfirmation(RateLimitResetCreditViewModel credit)
    {
        _isResetDialogOpen = true;
        try
        {
            var confirmation = new RateLimitResetConfirmationWindow(
                credit,
                _timeFormatPreference)
            {
                Owner = this
            };
            return confirmation.ShowDialog() == true;
        }
        finally
        {
            _isResetDialogOpen = false;
        }
    }

    private void ShowResetMessage(string message, MessageBoxImage image)
    {
        _isResetDialogOpen = true;
        try
        {
            System.Windows.MessageBox.Show(
                this,
                message,
                Strings.Get("Usage_RateLimitResets"),
                MessageBoxButton.OK,
                image);
        }
        finally
        {
            _isResetDialogOpen = false;
        }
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
        _tokenActivityMonitor?.RequestRefresh();
        return _usageMonitor.RefreshAsync();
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
                ownedDialogOpen: _settingsView is not null || _isResetDialogOpen);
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
        _trayIcon.Dispose();
        if (_tokenActivityMonitor is not null)
        {
            _tokenActivityMonitor.Updated -= TokenActivityMonitorOnUpdated;
            _tokenActivityMonitor.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        _activityMonitor.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _usageMonitor.DisposeAsync().AsTask().GetAwaiter().GetResult();
        if (closeAction == MainWindowCloseAction.CloseAndShutdownApplication)
        {
            System.Windows.Application.Current.Shutdown();
        }
    }
}
