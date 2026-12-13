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
using Binding = System.Windows.Data.Binding;
using CheckBox = System.Windows.Controls.CheckBox;

namespace StellaTide.Views.Controls;

public partial class SettingsView : System.Windows.Controls.UserControl
{
    private bool _suppressChangeEvents;

    internal SettingsView(
        ThemePreference themePreference,
        WidgetDensity widgetDensity,
        DisplayedLimitPreference displayedLimitPreference,
        bool fiveHourLimitAvailable,
        bool startWithWindowsEnabled,
        IActivityHookSetupService activityHookSetupService,
        ICodexLauncher codexLauncher,
        IReadOnlyList<PluginOption> plugins,
        AccentPalette accentPalette = AccentPalette.Blue,
        LanguagePreference languagePreference = LanguagePreference.System,
        TimeFormatPreference timeFormatPreference = TimeFormatPreference.Automatic,
        PluginSelection selection = default,
        bool hideScrollBars = false)
    {
        _suppressChangeEvents = true;
        InitializeComponent();
        // WPF otherwise scales up the first (16px) frame of the multi-size icon.
        var icon = new IconBitmapDecoder(
            new Uri("pack://application:,,,/StellaTide;component/Assets/StellaTide.ico"),
            BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        AboutIcon.Source = icon.Frames.MaxBy(frame => frame.PixelWidth);
        AboutVersion.Text = typeof(SettingsView).Assembly.GetName().Version?.ToString(3);
        ActivityDotsHost.Content = new ActivityHookSetupControl(
            activityHookSetupService,
            codexLauncher);
        InterfaceCategory.IsChecked = true;
        SetSelectedTheme(themePreference);
        SetSelectedAccentPalette(accentPalette);
        SetWidgetDensity(widgetDensity);
        HideScrollBarsOption.IsChecked = hideScrollBars;
        SetDisplayedLimitPreference(displayedLimitPreference);
        SetFiveHourLimitAvailability(fiveHourLimitAvailable);
        SetStartWithWindowsEnabled(startWithWindowsEnabled);
        SetLanguagePreference(languagePreference);
        SetTimeFormatPreference(timeFormatPreference);
        InitializeDetailedSectionOptions(plugins, selection);
        _suppressChangeEvents = false;
    }

    public event Action<ThemePreference>? ThemePreferenceChanged;

    public event Action<AccentPalette>? AccentPaletteChanged;

    public event Action<WidgetDensity>? WidgetDensityChanged;

    internal event Action<bool>? HideScrollBarsChanged;

    public event Action<DisplayedLimitPreference>? DisplayedLimitPreferenceChanged;

    internal event Action<PluginSelection>? SelectionChanged;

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

    private void Repository_OnClick(object sender, RoutedEventArgs e) =>
        CheckLinkOpened(GitHubReleaseLauncher.TryOpenRepository());

    private void License_OnClick(object sender, RoutedEventArgs e) =>
        CheckLinkOpened(GitHubReleaseLauncher.TryOpenLicense());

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

    public bool HasOpenPicker => LanguagePicker.IsDropDownOpen ||
        TimeFormatPicker.IsDropDownOpen || DisplayedLimitPicker.IsDropDownOpen;

    public bool CloseOpenPicker()
    {
        var closed = HasOpenPicker;
        LanguagePicker.IsDropDownOpen = false;
        TimeFormatPicker.IsDropDownOpen = false;
        DisplayedLimitPicker.IsDropDownOpen = false;
        return closed;
    }

    private void Category_OnChecked(object sender, RoutedEventArgs e)
    {
        InterfaceSection.Visibility = InterfaceCategory.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PluginsSection.Visibility = PluginsCategory.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RuntimeSection.Visibility = RuntimeCategory.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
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

    public void SetFiveHourLimitAvailability(bool available)
    {
        FiveHourLimitOption.IsEnabled = available;
        ToolTipService.SetIsEnabled(FiveHourLimitOption, !available);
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
        if (_suppressChangeEvents || sender is not CheckBox { Tag: int id } option)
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
        if (!_suppressChangeEvents && DisplayedLimitPicker.SelectedItem is ComboBoxItem { IsEnabled: true })
        {
            DisplayedLimitPreferenceChanged?.Invoke(SelectedDisplayedLimit);
        }
    }

    private void WidgetLayoutOption_OnChecked(object sender, RoutedEventArgs e)
    {
        if (!_suppressChangeEvents)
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
