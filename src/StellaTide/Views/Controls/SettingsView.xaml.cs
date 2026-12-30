using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Infrastructure.Settings;
using StellaTide.Infrastructure.Windows;
using StellaTide.Localization;
using StellaTide.Views.ViewModels;
using Binding = System.Windows.Data.Binding;
using CheckBox = System.Windows.Controls.CheckBox;

namespace StellaTide.Views.Controls;

public partial class SettingsView : System.Windows.Controls.UserControl
{
    private readonly ISessionActivityPlugin? _sessionActivity;
    private readonly IActivityHookSetupService? _hookSetup;
    private readonly ICodexLauncher? _launcher;
    private bool _changingActivity;
    private bool _suppressChangeEvents;
    private AutoResetState? _autoReset;
    private UpdateAction _updateAction;
    private Version? _notesVersion;

    internal SettingsView(
        ThemePreference themePreference,
        WidgetDensity widgetDensity,
        DisplayedLimitPreference displayedLimitPreference,
        bool fiveHourLimitAvailable,
        bool startWithWindowsEnabled,
        ISessionActivityPlugin? sessionActivity,
        IActivityHookSetupService? activityHookSetupService,
        ICodexLauncher? codexLauncher,
        IReadOnlyList<PluginOption> plugins,
        AccentPalette accentPalette = AccentPalette.Blue,
        LanguagePreference languagePreference = LanguagePreference.System,
        TimeFormatPreference timeFormatPreference = TimeFormatPreference.Automatic,
        PluginSelection selection = default,
        bool hideScrollBars = false,
        bool weeklyLimitAvailable = true)
    {
        _suppressChangeEvents = true;
        InitializeComponent();
        // WPF otherwise scales up the first (16px) frame of the multi-size icon.
        var icon = new IconBitmapDecoder(
            new Uri("pack://application:,,,/StellaTide;component/Assets/StellaTide.ico"),
            BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        AboutIcon.Source = icon.Frames.MaxBy(frame => frame.PixelWidth);
        AboutVersion.Text = typeof(SettingsView).Assembly.GetName().Version?.ToString(3);
        _sessionActivity = sessionActivity;
        _hookSetup = activityHookSetupService;
        _launcher = codexLauncher;
        RefreshSessionMonitoring();
        GeneralCategory.IsChecked = true;
        SetSelectedTheme(themePreference);
        SetSelectedAccentPalette(accentPalette);
        SetWidgetDensity(widgetDensity);
        HideScrollBarsOption.IsChecked = hideScrollBars;
        SetDisplayedLimitPreference(displayedLimitPreference);
        SetLimitAvailability(fiveHourLimitAvailable, weeklyLimitAvailable);
        SetStartWithWindowsEnabled(startWithWindowsEnabled);
        SetLanguagePreference(languagePreference);
        SetTimeFormatPreference(timeFormatPreference);
        InitializeDetailedSectionOptions(plugins, selection);
        if (sessionActivity is null) ShowSources(SourcePreferences.NewInstall, new(), busy: false, settingsError: false);
        _suppressChangeEvents = false;
    }

    public event Action<ThemePreference>? ThemePreferenceChanged;

    public event Action<AccentPalette>? AccentPaletteChanged;

    public event Action<WidgetDensity>? WidgetDensityChanged;

    internal event Action<bool>? HideScrollBarsChanged;

    public event Action<DisplayedLimitPreference>? DisplayedLimitPreferenceChanged;

    internal event Action<PluginSelection>? SelectionChanged;

    internal event Action? RetryModuleSaveRequested;

    internal event Action<bool, AutoResetState>? AutoResetChanged;

    internal event Action<bool>? UpdateOnStartupChanged;

    internal event Action<UpdateAction>? UpdateRequested;

    public event Action<bool>? StartWithWindowsChanged;

    public event Action<LanguagePreference>? LanguagePreferenceChanged;

    public event Action<TimeFormatPreference>? TimeFormatPreferenceChanged;

    public ThemePreference SelectedTheme =>
        LightThemeOption.IsChecked == true
            ? ThemePreference.Light
            : DarkThemeOption.IsChecked == true
                ? ThemePreference.Dark
                : ThemePreference.System;

    public AccentPalette SelectedAccentPalette =>
        VioletAccentOption.IsChecked == true
            ? AccentPalette.Violet
            : TealAccentOption.IsChecked == true
                ? AccentPalette.Teal
                : EmeraldAccentOption.IsChecked == true
                    ? AccentPalette.Emerald
                    : PinkAccentOption.IsChecked == true
                        ? AccentPalette.Pink
                        : AccentPalette.Blue;

    internal PluginSelection Selection { get; private set; }

    internal void ShowPluginPage() => PluginsCategory.IsChecked = true;

    internal void ShowModuleSaveFailure(bool failed)
    {
        ModuleSaveWarning.Visibility = Shown(failed);
        if (failed && ModuleSaveWarning.IsVisible)
            ModuleSaveWarning.BringIntoView();
    }

    private void RetryModuleSave_OnClick(object sender, RoutedEventArgs e) => RetryModuleSaveRequested?.Invoke();

    internal void RefreshSessionMonitoring(bool starting = false, bool startFailed = false)
    {
        if (_changingActivity || !_sources.CodexEnabled || _sessionActivity is null)
            return;
        var enabled = _sessionActivity.Enabled;
        SessionMonitoringOption.IsChecked = enabled || starting;
        ShowActivityTransition(starting);
        if (startFailed) ActivityChangeError.Visibility = Visibility.Visible;
        UpdateHookSetup();
    }

    private void UpdateHookSetup()
    {
        if (!_sources.CodexEnabled || _sessionActivity is null || _hookSetup is null || _launcher is null)
            return;
        var enabled = _sessionActivity.Enabled;
        if (ActivityDotsHost.Content is ActivityHookSetupControl current && current.Monitoring == enabled)
            return;

        // WPF loads collapsed children. Only Run needs the status summary.
        ActivityDotsHost.Content = RuntimeCategory.IsChecked == true && ActivityDotsHost.Visibility == Visibility.Visible
            ? new ActivityHookSetupControl(_hookSetup, _launcher, enabled)
            : null;
    }

    private void ShowActivityTransition(bool busy)
    {
        SessionMonitoringOption.IsEnabled = HookDetailsToggle.IsEnabled = ActivityDotsHost.IsEnabled = !busy;
        ActivityStarting.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        // The expanded details describe the previous listener until the
        // transition finishes. Preserve the user's expansion choice.
        ActivityStatus.Visibility = ActivityDotsHost.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void SessionMonitoring_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_sources.CodexEnabled || !SessionMonitoringOption.IsEnabled || _sessionActivity is null) return;
        var enabled = SessionMonitoringOption.IsChecked == true;
        _changingActivity = true;
        ShowActivityTransition(true);
        ActivitySaveWarning.Visibility = ActivityChangeError.Visibility = Visibility.Collapsed;
        try
        {
            await _sessionActivity.SetEnabledAsync(enabled);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException
                                   or InvalidOperationException or OperationCanceledException or ArgumentException)
        {
            if (_sessionActivity.Enabled == enabled) ActivitySaveWarning.Visibility = Visibility.Visible;
            else ActivityChangeError.Visibility = Visibility.Visible;
        }
        finally
        {
            _changingActivity = false;
            RefreshSessionMonitoring();
        }
    }

    internal void ShowUpdatePage()
    {
        CloseOpenPicker();
        RuntimeCategory.IsChecked = true;
        Dispatcher.InvokeAsync(() =>
        {
            if (IsLoaded && RuntimeCategory.IsChecked == true)
            {
                UpdateCard.BringIntoView();
                UpdateButton.Focus();
            }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    internal void ShowUpdate(UpdateCardViewModel model)
    {
        _updateAction = model.Action;
        UpdateTitle.Text = model.Title;
        UpdateDetail.Text = model.Detail;
        UpdateButton.Content = model.ButtonText;
        UpdateButton.Visibility = model.Action == UpdateAction.None ? Visibility.Collapsed : Visibility.Visible;
        UpdateButton.Style = (Style)FindResource(model.Action is UpdateAction.Restart or UpdateAction.Download
            ? "PrimaryDialogButton" : "DialogButton");
        UpdateProgress.Visibility = model.Progress.HasValue ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgress.Value = model.Progress ?? 0;
        ManualUpdateLink.Visibility = model.ShowManualLink ? Visibility.Visible : Visibility.Collapsed;
        ShowUpdateChannels(model.Channels);
        var hasNotes = !string.IsNullOrWhiteSpace(model.Notes);
        ReleaseDetails.Visibility = hasNotes ? Visibility.Visible : Visibility.Collapsed;
        if (!hasNotes || _notesVersion != model.ReleaseVersion)
        {
            ReleaseNotesToggle.IsChecked = false;
        }
        _notesVersion = model.ReleaseVersion;
        ReleaseNotes.Text = model.Notes;
    }

    private void UpdateButton_OnClick(object sender, RoutedEventArgs e) => UpdateRequested?.Invoke(_updateAction);

    private void ManualUpdate_OnClick(object sender, RoutedEventArgs e) => UpdateRequested?.Invoke(UpdateAction.Manual);

    internal void SetUpdateOnStartup(bool enabled)
    {
        _suppressChangeEvents = true;
        UpdateOnStartupOption.IsChecked = enabled;
        _suppressChangeEvents = false;
    }

    private void UpdateOnStartup_OnChanged(object sender, RoutedEventArgs e)
    {
        if (!_suppressChangeEvents)
        {
            UpdateOnStartupChanged?.Invoke(UpdateOnStartupOption.IsChecked == true);
        }
    }

    internal void ShowAutoReset(AutoResetState state, TimeFormatPreference timeFormat)
    {
        if (!_sources.CodexEnabled) return;
        _autoReset = state;
        _suppressChangeEvents = true;
        AutoResetOption.IsEnabled = state.CanEnable;
        AutoResetOption.Opacity = state.CanEnable ? 1 : 0.6;
        AutoResetOption.IsChecked = state.Enabled;
        _suppressChangeEvents = false;
        var message = state switch
        {
            { CanEnable: false } => Strings.Get("AutoReset_Unavailable"),
            { PreferenceError: true } => Strings.Get("AutoReset_Paused"),
            { Enabled: false } => Strings.Get("AutoReset_Description"),
            { IsRunning: true } => Strings.Get("AutoReset_Running"),
            { NextAttemptAt: { } next } => Strings.Format("AutoReset_Next", next.ToLocalTime(),
                TimeTextFormatter.FormatTimeWithSeconds(next.ToLocalTime(), timeFormat)),
            _ => Strings.Get("AutoReset_Waiting")
        };
        var result = state.LastResult switch
        {
            RateLimitResetUseStatus.Reset => Strings.Get("AutoReset_Success"),
            RateLimitResetUseStatus.NothingToReset => Strings.Get("AutoReset_Skipped"),
            RateLimitResetUseStatus.Failed or RateLimitResetUseStatus.TimedOut => Strings.Get("AutoReset_Failed"),
            _ => null
        };
        AutoResetDescription.Text = result is not null && state.Enabled && !state.IsRunning
            ? result + Environment.NewLine + message : message;
    }

    private void AutoReset_OnChanged(object sender, RoutedEventArgs e)
    {
        if (!_suppressChangeEvents && _sources.CodexEnabled && AutoResetOption.IsEnabled && _autoReset is { } observed)
        {
            AutoResetChanged?.Invoke(AutoResetOption.IsChecked == true, observed);
        }
    }

    private void Repository_OnClick(object sender, RoutedEventArgs e) =>
        CheckLinkOpened(GitHubReleaseLauncher.TryOpenRepository());

    private void License_OnClick(object sender, RoutedEventArgs e) =>
        CheckLinkOpened(GitHubReleaseLauncher.TryOpenLicense());

    private void RunDiagnostics_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_sources.CodexEnabled || !RunDiagnostics.IsEnabled) return;
        if (!WindowsDiagnostics.TryLaunch())
        {
            System.Windows.MessageBox.Show(Window.GetWindow(this),
                Strings.Get("Diagnostics_LaunchFailed"), Strings.Get("App_Name"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CheckLinkOpened(bool opened)
    {
        if (!opened)
        {
            System.Windows.MessageBox.Show(Window.GetWindow(this),
                Strings.Get("Settings_AboutOpenError"), Strings.Get("App_Name"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public DisplayedLimitPreference SelectedDisplayedLimit =>
        DisplayedLimitPicker.SelectedItem == WeeklyLimitOption
            ? DisplayedLimitPreference.Weekly
            : DisplayedLimitPicker.SelectedItem == MostConstrainedLimitOption
                ? DisplayedLimitPreference.MostConstrained
                : DisplayedLimitPreference.FiveHour;

    public WidgetDensity SelectedWidgetDensity =>
        DetailedLayoutOption.IsChecked == true
            ? WidgetDensity.Detailed
            : WidgetDensity.Compact;

    public bool StartWithWindowsEnabled => StartWithWindowsOption.IsChecked == true;

    public LanguagePreference SelectedLanguage =>
        LanguagePicker.SelectedItem == EnglishLanguageOption
            ? LanguagePreference.English
            : LanguagePicker.SelectedItem == SimplifiedChineseLanguageOption
                ? LanguagePreference.SimplifiedChinese
                : LanguagePreference.System;

    public TimeFormatPreference SelectedTimeFormat =>
        TimeFormatPicker.SelectedItem == TwentyFourHourTimeOption
            ? TimeFormatPreference.TwentyFourHour
            : TimeFormatPicker.SelectedItem == TwelveHourTimeOption
                ? TimeFormatPreference.TwelveHour
                : TimeFormatPreference.Automatic;

    public bool HasOpenPicker => LanguagePicker.IsDropDownOpen || TimeFormatPicker.IsDropDownOpen ||
        DisplayedLimitPicker.IsDropDownOpen || UpdateChannelPicker.IsDropDownOpen ||
        PinnedSourcePicker.IsDropDownOpen || AgyGroupPicker.IsDropDownOpen || AgyLimitPicker.IsDropDownOpen;

    public bool CloseOpenPicker()
    {
        var closed = HasOpenPicker;
        LanguagePicker.IsDropDownOpen = false;
        TimeFormatPicker.IsDropDownOpen = false;
        DisplayedLimitPicker.IsDropDownOpen = false;
        UpdateChannelPicker.IsDropDownOpen = false;
        PinnedSourcePicker.IsDropDownOpen = false;
        AgyGroupPicker.IsDropDownOpen = false;
        AgyLimitPicker.IsDropDownOpen = false;
        return closed;
    }

    private void Category_OnChecked(object sender, RoutedEventArgs e)
    {
        GeneralSection.Visibility = GeneralCategory.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PluginsSection.Visibility = PluginsCategory.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RuntimeSection.Visibility = RuntimeCategory.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (RuntimeCategory.IsChecked != true) ClearUpdateToken();
        else UpdateHookSetup();
        SettingsScrollViewer.ScrollToTop();
    }

    public void SetDisplayedLimitPreference(DisplayedLimitPreference preference)
    {
        var previousSuppression = _suppressChangeEvents;
        _suppressChangeEvents = true;
        DisplayedLimitPicker.SelectedItem = preference switch
        {
            DisplayedLimitPreference.Weekly => WeeklyLimitOption,
            DisplayedLimitPreference.MostConstrained => MostConstrainedLimitOption,
            _ => FiveHourLimitOption
        };
        _suppressChangeEvents = previousSuppression;
    }

    public void SetLimitAvailability(bool fiveHour, bool weekly)
    {
        FiveHourLimitOption.IsEnabled = fiveHour;
        ToolTipService.SetIsEnabled(FiveHourLimitOption, !fiveHour);
        WeeklyLimitOption.IsEnabled = weekly;
    }

    public void SetWidgetDensity(WidgetDensity density)
    {
        var previousSuppression = _suppressChangeEvents;
        _suppressChangeEvents = true;
        CompactLayoutOption.IsChecked = density == WidgetDensity.Compact;
        DetailedLayoutOption.IsChecked = density == WidgetDensity.Detailed;
        _suppressChangeEvents = previousSuppression;
    }

    public void SetStartWithWindowsEnabled(bool enabled)
    {
        var previousSuppression = _suppressChangeEvents;
        _suppressChangeEvents = true;
        StartWithWindowsOption.IsChecked = enabled;
        _suppressChangeEvents = previousSuppression;
    }

    public void SetLanguagePreference(LanguagePreference preference)
    {
        var previousSuppression = _suppressChangeEvents;
        _suppressChangeEvents = true;
        LanguagePicker.SelectedItem = preference switch
        {
            LanguagePreference.English => EnglishLanguageOption,
            LanguagePreference.SimplifiedChinese => SimplifiedChineseLanguageOption,
            _ => SystemLanguageOption
        };
        _suppressChangeEvents = previousSuppression;
    }

    public void SetTimeFormatPreference(TimeFormatPreference preference)
    {
        var previousSuppression = _suppressChangeEvents;
        _suppressChangeEvents = true;
        TimeFormatPicker.SelectedItem = preference switch
        {
            TimeFormatPreference.TwentyFourHour => TwentyFourHourTimeOption,
            TimeFormatPreference.TwelveHour => TwelveHourTimeOption,
            _ => AutomaticTimeOption
        };
        _suppressChangeEvents = previousSuppression;
    }

    private void InitializeDetailedSectionOptions(IReadOnlyList<PluginOption> plugins, PluginSelection selection)
    {
        Selection = selection;
        var switchStyle = (Style)FindResource("SettingsSwitch");
        var dividerStyle = (Style)FindResource("PreferenceDivider");

        foreach (var plugin in plugins)
        {
            if (DetailedSectionOptions.Children.Count > 0)
            {
                DetailedSectionOptions.Children.Add(new Border { Style = dividerStyle });
            }

            var option = new CheckBox
            {
                Style = switchStyle,
                Tag = plugin.Id,
                IsChecked = Selection.IsEnabled(plugin.Id)
            };
            var title = new Binding($"[{plugin.TitleResourceKey}]")
            {
                Source = Strings.Current,
                Mode = BindingMode.OneWay
            };
            option.SetBinding(ContentControl.ContentProperty, title);
            option.SetBinding(AutomationProperties.NameProperty, title);
            option.Checked += DetailedSectionOption_OnChanged;
            option.Unchecked += DetailedSectionOption_OnChanged;
            DetailedSectionOptions.Children.Add(option);
        }
    }

    private void DetailedSectionOption_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressChangeEvents || sender is not CheckBox { Tag: int id, IsEnabled: true } option)
        {
            return;
        }

        Selection = Selection.WithEnabled(id, option.IsChecked == true);
        SelectionChanged?.Invoke(Selection);
    }

    private void SetSelectedTheme(ThemePreference preference)
    {
        SystemThemeOption.IsChecked = preference == ThemePreference.System;
        LightThemeOption.IsChecked = preference == ThemePreference.Light;
        DarkThemeOption.IsChecked = preference == ThemePreference.Dark;
    }

    private void SetSelectedAccentPalette(AccentPalette palette)
    {
        BlueAccentOption.IsChecked = palette == AccentPalette.Blue;
        VioletAccentOption.IsChecked = palette == AccentPalette.Violet;
        TealAccentOption.IsChecked = palette == AccentPalette.Teal;
        EmeraldAccentOption.IsChecked = palette == AccentPalette.Emerald;
        PinkAccentOption.IsChecked = palette == AccentPalette.Pink;
    }

    private void ThemeOption_OnChecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressChangeEvents)
        {
            ThemePreferenceChanged?.Invoke(SelectedTheme);
        }
    }

    private void AccentPaletteOption_OnChecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressChangeEvents)
        {
            AccentPaletteChanged?.Invoke(SelectedAccentPalette);
        }
    }

    private void DisplayedLimitPicker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressChangeEvents && _sources.CodexEnabled && _sources.Pinned == QuotaSource.Codex &&
            DisplayedLimitPicker.IsEnabled && DisplayedLimitPicker.SelectedItem is ComboBoxItem { IsEnabled: true })
        {
            DisplayedLimitPreferenceChanged?.Invoke(SelectedDisplayedLimit);
        }
    }

    private void WidgetLayoutOption_OnChecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressChangeEvents && _sources.HasAny)
        {
            WidgetDensityChanged?.Invoke(SelectedWidgetDensity);
        }
    }

    private void HideScrollBarsOption_OnChanged(object sender, RoutedEventArgs e)
    {
        var hidden = HideScrollBarsOption.IsChecked == true;
        SettingsScrollViewer.VerticalScrollBarVisibility = hidden ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        if (!_suppressChangeEvents)
        {
            HideScrollBarsChanged?.Invoke(hidden);
        }
    }

    private void StartWithWindowsOption_OnChanged(object sender, RoutedEventArgs e)
    {
        if (!_suppressChangeEvents)
        {
            StartWithWindowsChanged?.Invoke(StartWithWindowsEnabled);
        }
    }

    private void LanguagePicker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressChangeEvents && LanguagePicker.SelectedItem is not null)
        {
            LanguagePreferenceChanged?.Invoke(SelectedLanguage);
        }
    }

    private void TimeFormatPicker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressChangeEvents && TimeFormatPicker.SelectedItem is not null)
        {
            TimeFormatPreferenceChanged?.Invoke(SelectedTimeFormat);
        }
    }
}
