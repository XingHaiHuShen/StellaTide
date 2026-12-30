using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Settings;
using StellaTide.Infrastructure.Windows;
using StellaTide.Localization;
using StellaTide.Views;
using StellaTide.Views.Controls;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

[Collection("Localization")]
public sealed class TaskbarSettingsMenuTests
{
    private static readonly string[] SharedTextStyles = ["SectionTitle", "SupportingText", "DialogTitle"];

    [Fact]
    public void SettingsUiOffersExpectedActionsAndThemeChoices()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                // Pumping Loaded and Unloaded also runs the queued WPF startup callback.
                // Load the theme directly so no widget or real services start.
                Strings.Current.SetCulture(CultureInfo.GetCultureInfo("en-US"));
                var application = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                application.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("/StellaTide;component/Views/Resources/WidgetTheme.xaml", UriKind.Relative)
                });
                application.Resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();
                var uiFont = Assert.IsType<FontFamily>(application.FindResource("UiFont"));
                Assert.Contains("Microsoft YaHei UI", uiFont.Source);
                foreach (var styleKey in SharedTextStyles)
                {
                    var text = new TextBlock { Style = Assert.IsType<Style>(application.FindResource(styleKey)) };
                    Assert.Equal(uiFont, text.FontFamily);
                }

                var themeTestDirectory = Path.Combine(
                    Path.GetTempPath(),
                    "StellaTide.Tests",
                    Guid.NewGuid().ToString("N"));
                var themeStore = new ThemePreferenceStore(
                    Path.Combine(themeTestDirectory, "theme.txt"));
                themeStore.Save(ThemePreference.Dark);
                var accentStore = new AccentPaletteStore(
                    Path.Combine(themeTestDirectory, "accent.txt"));
                accentStore.Save(AccentPalette.Violet);
                using var themeController = new AppThemeController(
                    application,
                    new ThemePreferenceMonitor(themeStore, new WindowsThemeMonitor()),
                    accentStore);
                var window = new TaskbarLabelWindow();
                try
                {
                ActivityHookSetupChecks.Verify(themeController);
                var usageText = Assert.IsType<Run>(window.FindName("UsageText"));
                Assert.Equal(uiFont, usageText.FontFamily);
                var menu = Assert.IsType<ContextMenu>(window.FindName("TaskbarMenu"));
                VerifyRestartMenu(window, menu);

                window.SetSystemTheme(EffectiveTheme.Light);
                TaskbarActivityIndicatorChecks.Verify(window);
                window.SetTimeFormatPreference(TimeFormatPreference.TwentyFourHour);
                window.UpdateUsage(
                    "Weekly limit",
                    15,
                    new DateTimeOffset(2030, 8, 31, 14, 5, 0, TimeSpan.Zero));
                var labelSurface = Assert.IsType<Border>(
                    window.FindName("LabelSurface"));
                Assert.Contains("Sat 14:05", Assert.IsType<string>(labelSurface.ToolTip));

                Assert.DoesNotContain(
                    menu.Items.OfType<MenuItem>(),
                    item => item.Header is "Open widget" or "Use desktop widget");
                Assert.Contains(
                    menu.Items.OfType<MenuItem>(),
                    item => string.Equals(
                        item.Header as string,
                        "Check for updates...",
                        StringComparison.Ordinal));
                Assert.Contains(
                    menu.Items.OfType<MenuItem>(),
                    item => string.Equals(
                        item.Header as string,
                        "Settings...",
                        StringComparison.Ordinal));
                Assert.DoesNotContain(
                    menu.Items.OfType<MenuItem>(),
                    item => string.Equals(
                        item.Header as string,
                        "Activity dots...",
                        StringComparison.Ordinal));
                Assert.DoesNotContain(
                    menu.Items.OfType<MenuItem>(),
                    item => string.Equals(
                        item.Header as string,
                        "Displayed limit",
                        StringComparison.Ordinal));
                Assert.DoesNotContain(
                    menu.Items.OfType<MenuItem>(),
                    item => string.Equals(
                        item.Header as string,
                        "Start with Windows",
                        StringComparison.Ordinal));

                var cases = new[]
                {
                    (ThemePreference.System, "SystemThemeOption"),
                    (ThemePreference.Light, "LightThemeOption"),
                    (ThemePreference.Dark, "DarkThemeOption")
                };
                foreach (var (preference, expectedOptionName) in cases)
                {
                    var settings = new SettingsView(
                        themePreference: preference,
                        widgetDensity: WidgetDensity.Compact,
                        startWithWindowsEnabled: false,
                        sessionActivity: new StubActivityPlugin(),
                        activityHookSetupService: new StubActivityHookSetupService(),
                        codexLauncher: new StubCodexLauncher(),
                        plugins: []);
                    var option = Assert.IsType<RadioButton>(
                        settings.FindName(expectedOptionName));
                    Assert.True(option.IsChecked);
                }

                var liveSettings = new SettingsView(
                    themePreference: ThemePreference.System,
                    widgetDensity: WidgetDensity.Compact,
                    startWithWindowsEnabled: false,
                    sessionActivity: new StubActivityPlugin(),
                    activityHookSetupService: new StubActivityHookSetupService(),
                    codexLauncher: new StubCodexLauncher(),
                    plugins: []);
                ThemePreference? changedPreference = null;
                liveSettings.ThemePreferenceChanged += preference =>
                    changedPreference = preference;

                var lightOption = Assert.IsType<RadioButton>(
                    liveSettings.FindName("LightThemeOption"));
                lightOption.IsChecked = true;

                Assert.Equal(ThemePreference.Light, changedPreference);
                VerifyPanelScrollBars(liveSettings);
                VerifyUpdateAndAutoReset(liveSettings);
                DiagnosticsWindowChecks.Verify(liveSettings);

                var activity = new StubActivityPlugin();
                var usageSettings = new SettingsView(
                    themePreference: ThemePreference.System,
                    widgetDensity: WidgetDensity.Compact,
                    startWithWindowsEnabled: true,
                    sessionActivity: activity,
                    activityHookSetupService: new StubActivityHookSetupService(),
                    codexLauncher: new StubCodexLauncher(),
                    plugins:
                    [
                        new(1, "Usage_SectionOverview"),
                        new(2, "Usage_SectionCreditsLimits"),
                        new(4, "Usage_SectionTokenActivity"),
                        PluginOption.UsageAnalysis
                    ],
                    accentPalette: AccentPalette.Violet,
                    timeFormatPreference: TimeFormatPreference.TwentyFourHour,
                    selection: new PluginSelection(4 | 16),
                    hideScrollBars: true);
                usageSettings.ShowCodexLimit(DisplayedUsageSelector.Resolve(null, DisplayedLimitPreference.Weekly));
                Assert.True(Assert.IsType<CheckBox>(usageSettings.FindName("HideScrollBarsOption")).IsChecked);
                Assert.Equal(ScrollBarVisibility.Hidden,
                    Assert.IsType<ScrollViewer>(usageSettings.FindName("SettingsScrollViewer")).VerticalScrollBarVisibility);
                VerifyDetailedModuleOptions(usageSettings);
                VerifyGeneralAndSessionMonitoring(usageSettings, activity);
                DetailedPluginChecks.Verify(themeTestDirectory);
                SourceHomeChecks.Verify();
                SessionActivityIndicatorChecks.Verify();
                Assert.NotNull(usageSettings.FindName("ActivityDotsSection"));
                var privacy = Assert.IsType<TextBlock>(usageSettings.FindName("AboutPrivacy"));
                Assert.Equal(TextWrapping.Wrap, privacy.TextWrapping);
                Assert.Contains("does not upload", privacy.Text, StringComparison.Ordinal);
                Assert.Contains("Codex CLI", privacy.Text, StringComparison.Ordinal);
                var languagePicker = Assert.IsType<ComboBox>(
                    usageSettings.FindName("LanguagePicker"));
                var popupItem = new ComboBoxItem { Style = languagePicker.ItemContainerStyle };
                Assert.Equal(uiFont, languagePicker.FontFamily);
                Assert.Equal(uiFont, popupItem.FontFamily);
                Assert.Equal(languagePicker.FontSize, popupItem.FontSize);
                var systemLanguageOption = Assert.IsType<ComboBoxItem>(
                    usageSettings.FindName("SystemLanguageOption"));
                Assert.Same(systemLanguageOption, languagePicker.SelectedItem);
                LanguagePreference? changedLanguage = null;
                usageSettings.LanguagePreferenceChanged += preference =>
                    changedLanguage = preference;
                var chineseLanguageOption = Assert.IsType<ComboBoxItem>(
                    usageSettings.FindName("SimplifiedChineseLanguageOption"));
                languagePicker.SelectedItem = chineseLanguageOption;
                Assert.Equal(LanguagePreference.SimplifiedChinese, changedLanguage);
                languagePicker.SelectedItem = systemLanguageOption;
                Assert.Equal(LanguagePreference.System, changedLanguage);
                var timeFormatPicker = Assert.IsType<ComboBox>(
                    usageSettings.FindName("TimeFormatPicker"));
                var twentyFourHourOption = Assert.IsType<ComboBoxItem>(
                    usageSettings.FindName("TwentyFourHourTimeOption"));
                Assert.Same(twentyFourHourOption, timeFormatPicker.SelectedItem);
                TimeFormatPreference? changedTimeFormat = null;
                usageSettings.TimeFormatPreferenceChanged += preference =>
                    changedTimeFormat = preference;
                var twelveHourOption = Assert.IsType<ComboBoxItem>(
                    usageSettings.FindName("TwelveHourTimeOption"));
                timeFormatPicker.SelectedItem = twelveHourOption;
                Assert.Equal(TimeFormatPreference.TwelveHour, changedTimeFormat);
                var automaticTimeOption = Assert.IsType<ComboBoxItem>(
                    usageSettings.FindName("AutomaticTimeOption"));
                timeFormatPicker.SelectedItem = automaticTimeOption;
                Assert.Equal(TimeFormatPreference.Automatic, changedTimeFormat);
                var activityDotsHost = Assert.IsType<ContentControl>(
                    usageSettings.FindName("ActivityDotsHost"));
                Assert.IsType<ActivityHookSetupControl>(activityDotsHost.Content);
                Assert.NotNull(usageSettings.FindName("BlueAccentOption"));
                var violetAccentOption = Assert.IsType<RadioButton>(
                    usageSettings.FindName("VioletAccentOption"));
                Assert.True(violetAccentOption.IsChecked);
                Assert.NotNull(usageSettings.FindName("TealAccentOption"));
                Assert.NotNull(usageSettings.FindName("EmeraldAccentOption"));
                Assert.NotNull(usageSettings.FindName("PinkAccentOption"));
                AccentPalette? changedAccentPalette = null;
                usageSettings.AccentPaletteChanged += palette =>
                    changedAccentPalette = palette;
                var emeraldAccentOption = Assert.IsType<RadioButton>(
                    usageSettings.FindName("EmeraldAccentOption"));
                emeraldAccentOption.IsChecked = true;

                Assert.Equal(AccentPalette.Emerald, changedAccentPalette);
                var displayedLimitPicker = Assert.IsType<ComboBox>(
                    usageSettings.FindName("DisplayedLimitPicker"));
                var weeklyOption = Assert.IsType<ComboBoxItem>(
                    usageSettings.FindName("WeeklyLimitOption"));
                var fiveHourOption = Assert.IsType<ComboBoxItem>(
                    usageSettings.FindName("FiveHourLimitOption"));
                Assert.Same(weeklyOption, displayedLimitPicker.SelectedItem);
                Assert.False(fiveHourOption.IsEnabled);

                DisplayedLimitPreference? changedLimit = null;
                usageSettings.DisplayedLimitPreferenceChanged += preference =>
                    changedLimit = preference;
                var mostConstrainedOption = Assert.IsType<ComboBoxItem>(
                    usageSettings.FindName("MostConstrainedLimitOption"));
                displayedLimitPicker.SelectedItem = mostConstrainedOption;

                Assert.Equal(DisplayedLimitPreference.MostConstrained, changedLimit);

                var startupOption = Assert.IsType<CheckBox>(
                    usageSettings.FindName("StartWithWindowsOption"));
                Assert.True(startupOption.IsChecked);
                bool? changedStartupState = null;
                usageSettings.StartWithWindowsChanged += enabled =>
                    changedStartupState = enabled;
                startupOption.IsChecked = false;

                Assert.False(changedStartupState);

                var compactLayoutOption = Assert.IsType<RadioButton>(
                    usageSettings.FindName("CompactLayoutOption"));
                Assert.True(compactLayoutOption.IsChecked);
                WidgetDensity? changedDensity = null;
                usageSettings.WidgetDensityChanged += density =>
                    changedDensity = density;
                var detailedLayoutOption = Assert.IsType<RadioButton>(
                    usageSettings.FindName("DetailedLayoutOption"));
                detailedLayoutOption.IsChecked = true;

                Assert.Equal(WidgetDensity.Detailed, changedDensity);
                SourceSettingsChecks.Verify(usageSettings);
                DetailedPluginChecks.VerifyModuleSaveFailure(themeTestDirectory);

                    var accentButton = new AccentButton
                    {
                        Content = "Accent action"
                    };
                    accentButton.Style = Assert.IsType<System.Windows.Style>(
                        application.FindResource("PrimaryDialogButton"));
                    accentButton.ApplyTemplate();
                    Assert.Equal(
                        Color.FromRgb(124, 58, 237),
                        Assert.IsType<SolidColorBrush>(accentButton.PrimaryBrush).Color);

                    themeController.SetAccentPalette(AccentPalette.Emerald);
                    accentButton.RaiseEvent(
                        new System.Windows.RoutedEventArgs(
                            System.Windows.FrameworkElement.LoadedEvent));
                    try
                    {
                        Assert.Equal(
                            Color.FromRgb(29, 145, 72),
                            Assert.IsType<SolidColorBrush>(accentButton.PrimaryBrush).Color);
                        Assert.Equal(
                            Color.FromRgb(29, 145, 72),
                            GetButtonSurfaceColor(accentButton));
                    }
                    finally
                    {
                        accentButton.RaiseEvent(
                            new System.Windows.RoutedEventArgs(
                                System.Windows.FrameworkElement.UnloadedEvent));
                    }

                TaskbarWindowInteropTests.VerifyNativeResizeRecovery(window);
                TaskbarWindowInteropTests.VerifyWatcherLifetime(window);
                }
                finally
                {
                    window.Close();
                    application.Shutdown();
                    if (Directory.Exists(themeTestDirectory))
                    {
                        Directory.Delete(themeTestDirectory, recursive: true);
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);

        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        try
        {
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo("zh-CN"));
        }
        finally
        {
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo("en-US"));
        }
    }

    private static void VerifyRestartMenu(TaskbarLabelWindow window, ContextMenu menu)
    {
        var restart = Assert.IsType<MenuItem>(menu.Items[^2]);
        var exit = Assert.IsType<MenuItem>(menu.Items[^1]);
        Assert.Equal("Restart", restart.Header);
        Assert.Equal("Exit", exit.Header);
        var original = Strings.Current.Culture;
        try
        {
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo("zh-CN"));
            Assert.Equal("重启", restart.Header);
            window.SetRestartEnabled(false);
            Assert.False(restart.IsEnabled);
            Assert.True(exit.IsEnabled);
            window.SetRestartEnabled(true);
            Assert.True(restart.IsEnabled);
            var restarts = 0;
            var exits = 0;
            window.RestartRequested += (_, _) => restarts++;
            window.ExitRequested += (_, _) => exits++;
            restart.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(1, restarts);
            Assert.Equal(0, exits);
        }
        finally
        {
            Strings.Current.SetCulture(original);
        }
    }

    private static void VerifyPanelScrollBars(SettingsView settings)
    {
        var option = Assert.IsType<CheckBox>(settings.FindName("HideScrollBarsOption"));
        Assert.False(option.IsChecked);
        Assert.Equal("Hide scroll bars", AutomationProperties.GetName(option));
        var compact = new CompactUsageView();
        var compactScroll = Assert.IsType<ScrollViewer>(compact.FindName("CompactScrollViewer"));
        Assert.IsType<StackPanel>(compactScroll.Content).MinHeight = 230;
        var details = new DetailedUsageView();
        var settingsScroll = Assert.IsType<ScrollViewer>(settings.FindName("SettingsScrollViewer"));
        var detailsScroll = Assert.IsType<ScrollViewer>(details.FindName("DetailsScrollViewer"));
        Assert.IsType<StackPanel>(detailsScroll.Content).MinHeight = 650;
        settings.HideScrollBarsChanged += hidden => compact.HideScrollBars = details.HideScrollBars = hidden;

        foreach (var hidden in new[] { false, true, false })
        {
            option.IsChecked = hidden;
            Assert.Equal(hidden, details.HideScrollBars);
            var size = new Size(350, 180);
            foreach (var (root, viewer) in new (UserControl, ScrollViewer)[]
                     { (settings, settingsScroll), (compact, compactScroll), (details, detailsScroll) })
            {
                root.Measure(size);
                root.Arrange(new Rect(size));
                root.UpdateLayout();
                Assert.True(viewer.ScrollableHeight > 0,
                    $"{viewer.Name}: {viewer.ExtentHeight} in {viewer.ViewportHeight} ({viewer.VerticalScrollBarVisibility})");
                Assert.Equal(hidden ? Visibility.Collapsed : Visibility.Visible, viewer.ComputedVerticalScrollBarVisibility);
                var presenter = Assert.IsType<ScrollContentPresenter>(
                    viewer.Template.FindName("PART_ScrollContentPresenter", viewer));
                Assert.True(presenter.CanVerticallyScroll);
                presenter.SetVerticalOffset(40);
                viewer.UpdateLayout();
                Assert.Equal(40, presenter.VerticalOffset);
                presenter.SetVerticalOffset(0);
            }
        }
    }

    private static void VerifyUpdateAndAutoReset(SettingsView view)
    {
        var actions = new List<UpdateAction>();
        view.UpdateRequested += actions.Add;
        view.ShowUpdatePage();
        Assert.True(Assert.IsType<RadioButton>(view.FindName("RuntimeCategory")).IsChecked);
        var startup = Assert.IsType<CheckBox>(view.FindName("UpdateOnStartupOption"));
        var startupChanges = new List<bool>();
        view.UpdateOnStartupChanged += startupChanges.Add;
        view.SetUpdateOnStartup(true);
        Assert.Empty(startupChanges);
        startup.IsChecked = false;
        Assert.False(Assert.Single(startupChanges));

        var package = new UpdateRelease(new Version(1, 1, 1), "• Example", 100, new string('A', 64),
            new Uri("https://example.invalid/release.zip")) { ChineseNotes = "• 示例" };
        var button = Assert.IsType<AccentButton>(view.FindName("UpdateButton"));
        var notes = Assert.IsType<TextBlock>(view.FindName("ReleaseNotes"));
        var progress = Assert.IsType<ProgressBar>(view.FindName("UpdateProgress"));
        void Show(UpdatePhase phase, bool portable = true) =>
            view.ShowUpdate(UpdateCardViewModel.Create(new UpdateState(phase, package, 42), new Version(1, 1, 0),
                "GitHub", portable));
        Show(UpdatePhase.Available);
        Assert.Equal("Download update", button.Content);
        Assert.Equal(package.EnglishNotes, notes.Text);
        VerifyLocalizedReleaseNotes(view, package);
        var recheck = view.RecheckUpdateLink;
        Assert.Equal(Visibility.Visible, recheck.Visibility);
        Assert.Equal("Check again", new TextRange(recheck.ContentStart, recheck.ContentEnd).Text);
        Assert.IsType<Hyperlink>(recheck.Inlines.FirstInline).RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Show(UpdatePhase.Downloading);
        Assert.Equal(Visibility.Collapsed, recheck.Visibility);
        Assert.Equal(Visibility.Visible, progress.Visibility);
        Assert.Equal(42, progress.Value);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Show(UpdatePhase.Ready);
        Assert.Equal(Visibility.Collapsed, recheck.Visibility);
        Assert.Equal(Visibility.Collapsed, progress.Visibility);
        Assert.Equal("Restart and update", button.Content);
        foreach (var (reason, key) in new[]
        {
            (UpdateBlocker.Diagnostics, "Update_CloseDiagnostics"),
            (UpdateBlocker.FileInUse, "Update_FileInUse")
        })
        {
            var waiting = UpdateCardViewModel.Create(new UpdateState(UpdatePhase.Ready, package) { BlockedBy = reason },
                new Version(1, 1, 0), "GitHub", true);
            view.ShowUpdate(waiting);
            Assert.Equal(Strings.Get(key), view.UpdateDetail.Text);
            Assert.Equal(UpdateAction.Restart, waiting.Action);
            Assert.Equal("Restart and update", button.Content);
            Assert.Equal(Visibility.Visible, button.Visibility);
            Assert.Equal(package.EnglishNotes, notes.Text);
        }
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Show(UpdatePhase.Installing);
        Assert.Equal(Visibility.Collapsed, button.Visibility);
        Show(UpdatePhase.Available, portable: false);
        Assert.Equal(Visibility.Visible, recheck.Visibility);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Show(UpdatePhase.DownloadFailed);
        Assert.Equal(Visibility.Visible, recheck.Visibility);
        Assert.Equal(Visibility.Visible, view.ManualUpdateLink.Visibility);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Show(UpdatePhase.CheckFailed);
        Assert.Equal(Visibility.Collapsed, recheck.Visibility);
        Assert.Equal(Visibility.Visible, view.ManualUpdateLink.Visibility);
        Assert.Equal([UpdateAction.Check, UpdateAction.Download, UpdateAction.Cancel, UpdateAction.Restart,
            UpdateAction.Manual, UpdateAction.Download], actions);
        VerifyUpdateChannels(view, package);

        view.ShowPluginPage();
        var autoReset = Assert.IsType<CheckBox>(view.FindName("AutoResetOption"));
        Assert.False(autoReset.IsEnabled);
        var changes = new List<(bool Enabled, AutoResetState Observed)>();
        view.AutoResetChanged += (enabled, observed) => changes.Add((enabled, observed));
        var state = new AutoResetState(true, false, null, false, null);
        view.ShowAutoReset(state, TimeFormatPreference.Automatic);
        Assert.True(autoReset.IsEnabled);
        Assert.False(autoReset.IsChecked);
        autoReset.IsChecked = true;
        Assert.Same(state, Assert.Single(changes).Observed);
        view.ShowAutoReset(state, TimeFormatPreference.Automatic);
        Assert.False(autoReset.IsChecked);
        Assert.Single(changes);
        view.ShowAutoReset(state with { PreferenceError = true }, TimeFormatPreference.Automatic);
        Assert.Contains("paused", Assert.IsType<TextBlock>(view.FindName("AutoResetDescription")).Text,
            StringComparison.OrdinalIgnoreCase);
        Assert.False(autoReset.IsChecked);
        Assert.Single(changes);
        var confirmation = new RateLimitResetConfirmationWindow();
        Assert.Contains("crash", Assert.IsType<TextBlock>(confirmation.FindName("DescriptionText")).Text,
            StringComparison.OrdinalIgnoreCase);
        Assert.True(Assert.IsType<Button>(confirmation.FindName("CancelButton")).IsDefault);
        Assert.False(Assert.IsType<AccentButton>(confirmation.FindName("ConfirmButton")).IsDefault);
        confirmation.Close();
    }

    private static void VerifyLocalizedReleaseNotes(SettingsView view, UpdateRelease package)
    {
        var language = new AppLanguageController(LanguagePreference.English, CultureInfo.GetCultureInfo("zh-CN"),
            Strings.Current.WindowsRegionalCulture);
        void Show(UpdateRelease release, UpdatePhase phase = UpdatePhase.Available) =>
            view.ShowUpdate(UpdateCardViewModel.Create(new UpdateState(phase, release), new Version(1, 1, 0),
                "GitHub", true));

        Assert.Equal(Visibility.Visible, view.ReleaseDetails.Visibility);
        Assert.False(view.ReleaseNotesToggle.IsChecked);
        view.ReleaseNotesToggle.IsChecked = true;
        try
        {
            language.SetPreference(LanguagePreference.System);
            Show(package);
            Assert.Equal("更新内容", view.ReleaseNotesToggle.Content);
            Assert.Equal("重新检查", new TextRange(view.RecheckUpdateLink.ContentStart, view.RecheckUpdateLink.ContentEnd).Text);
            Assert.Equal(package.ChineseNotes, view.ReleaseNotes.Text);
            Assert.True(view.ReleaseNotesToggle.IsChecked);
            view.ShowUpdate(UpdateCardViewModel.Create(
                new UpdateState(UpdatePhase.Ready, package) { BlockedBy = UpdateBlocker.FileInUse },
                new Version(1, 1, 0), "GitHub", true));
            Assert.Contains("占用", view.UpdateDetail.Text, StringComparison.Ordinal);
            Assert.Equal("重启并更新", view.UpdateButton.Content);
            Assert.True(view.ReleaseNotesToggle.IsChecked);
            Show(package, UpdatePhase.Downloading);
            Assert.Equal(package.ChineseNotes, view.ReleaseNotes.Text);
            Assert.True(view.ReleaseNotesToggle.IsChecked);
        }
        finally
        {
            language.SetPreference(LanguagePreference.English);
        }
        Show(package);
        Assert.Equal("What’s new", view.ReleaseNotesToggle.Content);
        Assert.Equal(package.EnglishNotes, view.ReleaseNotes.Text);
        Assert.True(view.ReleaseNotesToggle.IsChecked);

        var next = package with { Version = new Version(1, 1, 2) };
        Show(next);
        Assert.False(view.ReleaseNotesToggle.IsChecked);
        view.ReleaseNotesToggle.IsChecked = true;
        Show(next with { EnglishNotes = string.Empty, ChineseNotes = string.Empty });
        Assert.Equal(Visibility.Collapsed, view.ReleaseDetails.Visibility);
        Assert.Empty(view.ReleaseNotes.Text);
        Assert.False(view.ReleaseNotesToggle.IsChecked);
        Assert.Equal("Download update", view.UpdateButton.Content);
        Show(package);
    }

    private static void VerifyUpdateChannels(SettingsView view, UpdateRelease package)
    {
        var picker = Assert.IsType<ComboBox>(view.FindName("UpdateChannelPicker"));
        var password = Assert.IsType<PasswordBox>(view.FindName("UpdateToken"));
        var save = Assert.IsType<AccentButton>(view.FindName("VerifyTokenButton"));
        var editor = Assert.IsType<StackPanel>(view.FindName("UpdateTokenEditor"));
        var problem = Assert.IsType<TextBlock>(view.FindName("TokenValidationError"));
        var warning = Assert.IsType<TextBlock>(view.FindName("UpdateChannelWarning"));
        var quota = Assert.IsType<TextBlock>(view.FindName("UpdateTokenQuota"));
        var changes = new List<UpdateChannel>();
        view.UpdateChannelChanged += channel => { changes.Add(channel); return true; };
        view.UpdateTokenSubmitted += _ => Task.FromResult<UpdateProblem?>(new(UpdateQueryFailure.InvalidToken));
        void Show(UpdateAccess access, UpdatePhase phase = UpdatePhase.Current, UpdateProblem? error = null)
        {
            var state = new UpdateState(phase, package with { Quota = new UpdateQuota(4999, 5000) })
                { Access = access, Problem = error };
            view.ShowUpdate(UpdateCardViewModel.Create(state, package.Version, "GitHub", true));
        }

        Assert.Equal(Visibility.Collapsed, view.UpdateChannels.Visibility);
        Show(new(false, UpdateChannel.GitHubAnonymous));
        Assert.Equal(0, picker.SelectedIndex);
        Assert.Equal(["GitHub (anonymous)", "GitHub (personal)"],
            picker.Items.OfType<ComboBoxItem>().Select(i => i.Content));
        Assert.Equal(Visibility.Collapsed, editor.Visibility);
        picker.SelectedIndex = 1;
        Assert.Empty(changes);
        Assert.Equal(Visibility.Visible, editor.Visibility);
        Assert.False(save.IsEnabled);
        var sample = Guid.NewGuid().ToString("N");
        password.Password = sample;
        Assert.True(save.IsEnabled);
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Empty(password.Password);
        Assert.Equal(Visibility.Visible, problem.Visibility);
        Assert.DoesNotContain(sample, problem.Text, StringComparison.Ordinal);
        password.Password = sample;
        picker.SelectedIndex = 0;
        Assert.Empty(password.Password);
        Assert.Equal(Visibility.Collapsed, editor.Visibility);

        // Starting a download from an existing anonymous result abandons unfinished setup.
        picker.SelectedIndex = 1;
        password.Password = sample;
        Show(new(false, UpdateChannel.GitHubAnonymous), UpdatePhase.Ready);
        Assert.Empty(password.Password);
        Assert.Equal(0, picker.SelectedIndex);
        Assert.Equal(Visibility.Collapsed, view.UpdateTokenPanel.Visibility);

        Show(new(true, UpdateChannel.GitHubPersonal, Verified: true));
        Assert.Equal(1, picker.SelectedIndex);
        Assert.Empty(changes);
        Assert.Equal(Visibility.Visible, quota.Visibility);
        Assert.Contains("4,999", quota.Text, StringComparison.Ordinal);
        Show(new(true, UpdateChannel.GitHubPersonal, Fallback: UpdateQueryFailure.InvalidToken), UpdatePhase.CheckFailed,
            new UpdateProblem(UpdateQueryFailure.RateLimited));
        Assert.Equal(Visibility.Visible, editor.Visibility);
        Assert.Equal(Visibility.Collapsed, quota.Visibility);
        Assert.Contains("invalid", warning.Text, StringComparison.Ordinal);
        Assert.Contains("GitHub (anonymous)", view.UpdateDetail.Text, StringComparison.Ordinal);
        password.Password = sample;
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains("unchanged", problem.Text, StringComparison.Ordinal);
        password.Password = sample;
        view.ShowPluginPage();
        Assert.Empty(password.Password);
        view.ShowUpdatePage();
        Show(new(true, UpdateChannel.GitHubPersonal), UpdatePhase.Downloading);
        Assert.False(picker.IsEnabled);
        Show(new(true, UpdateChannel.GitHubPersonal));
        picker.SelectedIndex = 0;
        Assert.Equal(UpdateChannel.GitHubAnonymous, Assert.Single(changes));
    }

    private static void VerifyDetailedModuleOptions(SettingsView settings)
    {
        var pluginsCategory = Assert.IsType<RadioButton>(settings.FindName("PluginsCategory"));
        Assert.Equal("Plugins", Assert.IsType<string>(pluginsCategory.Content));
        pluginsCategory.IsChecked = true;
        var section = Assert.IsType<StackPanel>(settings.FindName("PluginsSection"));
        Assert.Equal(Visibility.Visible, section.Visibility);

        var optionsPanel = Assert.IsType<StackPanel>(settings.FindName("DetailedSectionOptions"));
        var options = optionsPanel.Children.OfType<CheckBox>().ToArray();
        Assert.Collection(
            options,
            option => Assert.Equal(1, option.Tag),
            option => Assert.Equal(2, option.Tag),
            option => Assert.Equal(4, option.Tag),
            option => Assert.Equal(8, option.Tag));
        var tokenOption = options[2];
        Assert.Equal(Assert.IsType<string>(tokenOption.Content), AutomationProperties.GetName(tokenOption));
        Assert.False(tokenOption.IsChecked);
        Assert.Equal(new PluginSelection(4 | 16), settings.Selection);
        var analysis = options[3];
        Assert.False(analysis.IsChecked);
        Assert.Equal(Strings.Get("Usage_SectionUsageAnalysis"), analysis.Content);
        Assert.Equal(Strings.Get("Usage_SectionUsageAnalysis"), AutomationProperties.GetName(analysis));

        var changes = new List<PluginSelection>();
        settings.SelectionChanged += changes.Add;
        tokenOption.IsChecked = true;
        Assert.Equal(new PluginSelection(16), Assert.Single(changes));
        foreach (var option in options)
        {
            option.IsChecked = false;
        }

        Assert.Equal(new PluginSelection(1 | 2 | 4 | 16), settings.Selection);
        Assert.Equal(settings.Selection, changes[^1]);
        analysis.IsChecked = true;
        Assert.Equal(new PluginSelection(1 | 2 | 4 | 8 | 16), changes[^1]);
    }

    private static void VerifyGeneralAndSessionMonitoring(SettingsView settings, StubActivityPlugin activity)
    {
        var general = Assert.IsType<StackPanel>(settings.FindName("GeneralSection"));
        var generalTab = Assert.IsType<RadioButton>(settings.FindName("GeneralCategory"));
        Assert.Equal("General", generalTab.Content);
        foreach (var name in new[] { "SystemThemeOption", "DisplayedLimitPicker", "LanguagePicker",
                                      "TimeFormatPicker", "StartWithWindowsOption" })
            Assert.True(general.IsAncestorOf(Assert.IsAssignableFrom<UIElement>(settings.FindName(name))));
        var plugins = Assert.IsType<StackPanel>(settings.FindName("PluginsSection"));
        Assert.True(plugins.IsAncestorOf(Assert.IsType<CheckBox>(settings.FindName("AutoResetOption"))));
        Assert.Null(settings.FindName("ManageActivityButton"));
        var selection = settings.Selection;
        var runtime = Assert.IsType<RadioButton>(settings.FindName("RuntimeCategory"));
        runtime.IsChecked = true;
        var option = Assert.IsType<CheckBox>(settings.FindName("SessionMonitoringOption"));
        Assert.False(plugins.IsAncestorOf(option));
        var host = Assert.IsType<ContentControl>(settings.FindName("ActivityDotsHost"));
        Assert.True(option.IsChecked);
        Assert.True(Assert.IsType<StackPanel>(settings.FindName("ActivityDotsSection")).IsAncestorOf(option));
        option.IsChecked = false;
        Assert.True(activity.Enabled);
        option.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.False(activity.Enabled);
        var disabled = Assert.IsType<ActivityHookSetupViewModel>(
            Assert.IsType<ActivityHookSetupControl>(host.Content).DataContext);
        Assert.False(disabled.CanRefresh);
        Assert.False(disabled.CanInstall);
        Assert.True(disabled.CanUninstall);
        var details = Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(settings.FindName("HookDetailsToggle"));
        details.IsChecked = true;
        settings.RefreshSessionMonitoring(starting: true);
        Assert.True(option.IsChecked);
        Assert.False(option.IsEnabled);
        Assert.Equal(Visibility.Visible, Assert.IsType<TextBlock>(settings.FindName("ActivityStarting")).Visibility);
        Assert.Equal(Visibility.Collapsed, Assert.IsType<StackPanel>(settings.FindName("ActivityStatus")).Visibility);
        Assert.Equal(Visibility.Collapsed, host.Visibility);
        settings.RefreshSessionMonitoring(startFailed: true);
        Assert.Equal(Visibility.Visible, host.Visibility);
        Assert.True(details.IsChecked);
        Assert.False(option.IsChecked);
        Assert.True(option.IsEnabled);
        Assert.Equal(Visibility.Visible, Assert.IsType<TextBlock>(settings.FindName("ActivityChangeError")).Visibility);
        settings.ShowPluginPage();
        runtime.IsChecked = true;
        Assert.False(option.IsChecked);
        activity.FailSave = true;
        option.IsChecked = true;
        option.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.True(activity.Enabled);
        Assert.True(option.IsChecked);
        Assert.True(Assert.IsType<ActivityHookSetupControl>(host.Content).Monitoring);
        Assert.Equal(Visibility.Visible, host.Visibility);
        Assert.True(details.IsChecked);
        Assert.Equal(Visibility.Visible, Assert.IsType<TextBlock>(settings.FindName("ActivitySaveWarning")).Visibility);
        Assert.Equal(Visibility.Collapsed, Assert.IsType<TextBlock>(settings.FindName("ActivityChangeError")).Visibility);
        Assert.Equal(selection, settings.Selection);
        Assert.Equal(2, activity.Changes);
    }

    private sealed class StubActivityPlugin : ISessionActivityPlugin
    {
        public bool Enabled { get; private set; } = true;
        public bool FailSave { get; set; }
        public int Changes { get; private set; }
        public Task SetEnabledAsync(bool enabled, bool remember = true)
        {
            Enabled = enabled;
            Changes++;
            return FailSave ? Task.FromException(new IOException()) : Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static Color GetButtonSurfaceColor(Button button)
    {
        var surface = Assert.IsType<Border>(button.Template.FindName("ButtonSurface", button));
        return Assert.IsType<SolidColorBrush>(surface.Background).Color;
    }

    private sealed class StubActivityHookSetupService : IActivityHookSetupService
    {
        public Task<ActivityHookSetupStatus> GetStatusAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ActivityHookSetupStatus(ActivityHookSetupState.Active));

        public ActivityHookChangePreview PrepareChange(ActivityHookChangeKind kind) =>
            new(kind, HasChanges: false, ProposedContent: string.Empty);

        public void ApplyChange(ActivityHookChangePreview preview)
        {
        }
    }

    private sealed class StubCodexLauncher : ICodexLauncher
    {
        public void OpenInteractive()
        {
        }
    }
}
