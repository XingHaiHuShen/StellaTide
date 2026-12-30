using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Domain;
using StellaTide.Infrastructure.Settings;
using StellaTide.Localization;
using StellaTide.Views.Controls;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

// Runs inside the existing STA application with the same synthetic hook and reset services.
internal static class SourceSettingsChecks
{
    internal static void Verify(SettingsView view)
    {
        VerifySetup();
        VerifyCodexFallback();
        var standalone = new SettingsView(ThemePreference.System, WidgetDensity.Compact,
            false, null, null, null, PluginOption.ForSource(QuotaSource.Antigravity));
        VerifySingleSource(standalone);
        standalone.ShowSourcesPage();
        standalone.RefreshSessionMonitoring();
        Assert.True(standalone.PluginsCategory.IsChecked);
        Assert.Null(standalone.ActivityDotsHost.Content);
        Assert.Equal(Visibility.Collapsed, standalone.ActivityDotsSection.Visibility);
        var switches = standalone.DetailedSectionOptions.Children.OfType<CheckBox>().ToArray();
        Assert.Equal([PluginOption.Overview.Id, PluginOption.TokenActivity.Id, PluginOption.UsageAnalysis.Id],
            switches.Select(item => (int)item.Tag));
        var activity = switches[1];
        var analysis = switches[2];
        Assert.Equal(Visibility.Visible, activity.Visibility);
        Assert.Equal(Visibility.Visible, analysis.Visibility);
        Assert.True(activity.IsChecked);
        Assert.False(analysis.IsChecked);
        ((IToggleProvider)new CheckBoxAutomationPeer(activity)).Toggle();
        ((IToggleProvider)new CheckBoxAutomationPeer(analysis)).Toggle();
        Assert.Equal(new TokenModules(false, true), TokenModules.From(standalone.Selection));
        ((IToggleProvider)new CheckBoxAutomationPeer(activity)).Toggle();
        Assert.Equal(new TokenModules(true, true), TokenModules.From(standalone.Selection));
        standalone.SourcesChanged += next => standalone.ShowSources(next, new(), false, false);
        ((IToggleProvider)new CheckBoxAutomationPeer(standalone.AgySource)).Toggle();
        Assert.False(standalone.AgySource.IsChecked);
        Assert.Equal(Visibility.Visible, standalone.NoSourcesHint.Visibility);
        Assert.Equal(Visibility.Collapsed, activity.Visibility);
        Assert.Equal(Visibility.Collapsed, analysis.Visibility);

        var changes = new List<SourcePreferences>();
        var limits = new List<DisplayedLimitPreference>();
        view.SourcesChanged += changes.Add;
        view.DisplayedLimitPreferenceChanged += limits.Add;
        // Settings is reachable from the tray before the initial selection is confirmed.
        view.ShowSources(SourcePreferences.NewInstall, new(), busy: false, settingsError: false);
        Assert.Equal(Visibility.Visible, view.FinishSetupHint.Visibility);
        Assert.Equal(Visibility.Collapsed, view.NoSourcesHint.Visibility);
        Assert.False(view.CodexSource.IsEnabled);
        Assert.False(view.AgySource.IsEnabled);
        view.CodexSource.IsChecked = true;
        view.AgySource.IsChecked = true;
        Assert.False(view.CodexSource.IsChecked);
        Assert.False(view.AgySource.IsChecked);
        Assert.Empty(changes);
        view.ShowSources(new(false, false), new(), busy: false, settingsError: false);
        Assert.Equal(Visibility.Collapsed, view.FinishSetupHint.Visibility);
        Assert.Equal(Visibility.Visible, view.NoSourcesHint.Visibility);
        Assert.True(view.CodexSource.IsEnabled);
        Assert.True(view.AgySource.IsEnabled);
        view.ShowSources(SourcePreferences.Legacy, new(), busy: false, settingsError: false);
        Assert.Equal(Visibility.Collapsed, view.PinnedSourceRow.Visibility);
        Assert.Equal(Visibility.Visible, view.CodexLimitRow.Visibility);
        Assert.Equal(Visibility.Collapsed, view.AgyConnection.Visibility);
        Assert.False(view.FiveHourLimitOption.IsEnabled);
        Assert.Empty(changes);

        // The confirmation lives in the host. Cancellation keeps the current switch on.
        view.CodexSource.IsChecked = false;
        Assert.True(view.CodexSource.IsChecked);
        Assert.False(Assert.Single(changes).HasAny);
        changes.Clear();
        ((IToggleProvider)new CheckBoxAutomationPeer(view.AgySource)).Toggle();
        Assert.False(view.AgySource.IsChecked);
        var both = Assert.Single(changes);
        Assert.True(both.BothEnabled);
        Assert.Equal(QuotaSource.Codex, both.Pinned);
        changes.Clear();
        view.ShowSources(both, new(), false, false);
        Assert.Equal(Visibility.Visible, view.PinnedSourceRow.Visibility);
        view.PinnedSourcePicker.SelectedItem = view.PinAntigravity;
        var pinned = both.Pin(QuotaSource.Antigravity);
        Assert.Equal(pinned, Assert.Single(changes));
        changes.Clear();

        var weekly = new AntigravityBucket("gemini-weekly", AntigravityPeriod.Weekly, 0.2, null, null, false);
        var five = new AntigravityBucket("gemini-5h", AntigravityPeriod.FiveHours, 0, null, null, false);
        var reading = new AntigravityReading(new AntigravityQuota([weekly], []), DateTimeOffset.UnixEpoch);
        view.ShowSources(pinned, reading, false, false);
        Assert.Equal(Visibility.Collapsed, view.AgyGroupRow.Visibility);
        Assert.Equal(Visibility.Visible, view.AgyLimitRow.Visibility);
        Assert.Same(view.AgyFiveHourOption, view.AgyLimitPicker.SelectedItem);
        Assert.False(view.AgyFiveHourOption.IsEnabled);
        Assert.False(view.AgyLowestOption.IsEnabled);
        Assert.Equal(Visibility.Collapsed, view.AgyLowestOption.Visibility);
        Assert.Contains(AntigravityDisplay.PeriodName(AntigravityPeriod.Weekly), view.AgySelectionHint.Text, StringComparison.Ordinal);
        Assert.Empty(changes);
        view.AgyLimitPicker.SelectedItem = view.AgyWeeklyOption;
        Assert.Equal(pinned with { Window = DisplayedLimitPreference.Weekly }, Assert.Single(changes));
        changes.Clear();
        var third = pinned.Pin(AntigravityGroup.ThirdParty, DisplayedLimitPreference.FiveHour);
        view.ShowSources(third, reading, false, false);
        Assert.Equal(Visibility.Visible, view.AgyGroupRow.Visibility);
        Assert.Equal(Visibility.Collapsed, view.AgyLimitRow.Visibility);
        Assert.Same(view.ThirdPartyOption, view.AgyGroupPicker.SelectedItem);
        Assert.Equal(Strings.Get("Sources_MissingSelection"), view.AgySelectionHint.Text);
        Assert.Empty(changes);
        view.AgyGroupPicker.SelectedItem = view.GeminiOption;
        Assert.Equal(pinned, Assert.Single(changes));
        changes.Clear();
        view.ShowSources(pinned, new(new([weekly, five], [])), false, false);
        Assert.True(view.AgyLowestOption.IsEnabled);
        Assert.Equal(Visibility.Visible, view.AgyLowestOption.Visibility);
        view.AgyLimitPicker.SelectedItem = view.AgyLowestOption;
        Assert.Equal(pinned with { Window = DisplayedLimitPreference.MostConstrained }, Assert.Single(changes));
        changes.Clear();
        var count = new AntigravityBucket("3p-weekly", AntigravityPeriod.Weekly, null, 0, null, false);
        view.ShowSources(third, new(new([weekly], [count])), false, false);
        Assert.False(view.AgyLowestOption.IsEnabled);
        Assert.True(view.AgyWeeklyOption.IsEnabled);
        view.AgyLimitPicker.SelectedItem = view.AgyWeeklyOption;
        Assert.Equal(third with { Window = DisplayedLimitPreference.Weekly }, Assert.Single(changes));
        changes.Clear();
        view.ShowCodexLimit(DisplayedUsageSelector.Resolve(null, DisplayedLimitPreference.Weekly));
        Assert.Empty(limits);
        view.ShowSources(both, reading, false, false);
        Assert.Same(view.WeeklyLimitOption, view.DisplayedLimitPicker.SelectedItem);
        view.DisplayedLimitPicker.SelectedItem = view.MostConstrainedLimitOption;
        Assert.Equal(DisplayedLimitPreference.MostConstrained, Assert.Single(limits));
        Assert.Empty(changes);
        VerifyDisabledCodex(view, pinned.Enable(QuotaSource.Codex, false), changes);
    }

    private static void VerifyCodexFallback()
    {
        var five = new UsageWindow("5h limit", 20, 300, null);
        var week = new UsageWindow("Weekly limit", 65, 10_080, null);
        var month = new UsageWindow("30d limit", 65, 43_200, null);
        static UsageSnapshot Reading(params UsageWindow[] windows) =>
            new(new([new("codex", "Codex", true, windows, null, null, null, null)], "pro", null),
                DateTimeOffset.UnixEpoch);

        var view = new SettingsView(ThemePreference.System, WidgetDensity.Compact, false, null, null, null, []);
        var changes = new List<DisplayedLimitPreference>();
        view.DisplayedLimitPreferenceChanged += changes.Add;
        foreach (var (available, saved, option, expected) in new[]
        {
            (week, DisplayedLimitPreference.FiveHour, view.WeeklyLimitOption, DisplayedLimitPreference.Weekly),
            (month, DisplayedLimitPreference.FiveHour, view.MostConstrainedLimitOption, DisplayedLimitPreference.MostConstrained),
            (five, DisplayedLimitPreference.Weekly, view.FiveHourLimitOption, DisplayedLimitPreference.FiveHour)
        })
        {
            var sources = new SourcePreferences(true, true).PinCodex(saved);
            var fallback = DisplayedUsageSelector.Resolve(Reading(available), saved);
            Assert.Equal(expected, fallback.Effective);
            view.ShowSources(sources, new(), false, false);
            view.ShowCodexLimit(fallback);
            view.ShowSources(sources.Pin(QuotaSource.Antigravity), new(), false, false);
            view.ShowSources(sources, new(), false, false);
            view.ShowCodexLimit(fallback);
            Assert.Equal(saved, view.SelectedDisplayedLimit);
            var selected = Assert.IsType<ComboBoxItem>(view.DisplayedLimitPicker.SelectedItem);
            Assert.False(selected.IsEnabled);
            // The collapsed picker binds the short name. Keep the longer
            // availability message in the drop-down where there is room.
            if (saved == DisplayedLimitPreference.FiveHour)
            {
                Assert.Equal(Strings.Get("Usage_FiveHourLimit"), selected.Content);
                var label = Assert.IsType<TextBlock>(selected.ContentTemplate.LoadContent());
                Assert.Equal(Strings.Get("Settings_FiveHourUnavailableOption"), label.Text);
            }
            Assert.True(option.IsEnabled);
            Assert.Empty(changes);

            view.DisplayedLimitPicker.SelectedItem = option;
            Assert.Equal(expected, Assert.Single(changes));
            view.ShowCodexLimit(DisplayedUsageSelector.Resolve(Reading(five, week), expected));
            Assert.Same(option, view.DisplayedLimitPicker.SelectedItem);
            Assert.Single(changes);
            changes.Clear();
        }
    }

    private static void VerifySingleSource(SettingsView view)
    {
        var pinned = new SourcePreferences(false, true, QuotaSource.Antigravity);
        var five = new AntigravityBucket("gemini-5h", AntigravityPeriod.FiveHours, 0, null, null, false);
        var weekly = new AntigravityBucket("gemini-weekly", AntigravityPeriod.Weekly, 0.7, null, null, false);
        var disabled = new AntigravityBucket("3p-weekly", AntigravityPeriod.Weekly, null, null, null, true);
        var changes = new List<SourcePreferences>();
        view.SourcesChanged += changes.Add;
        foreach (var reading in new AntigravityReading[]
        {
            new(), new(Refreshing: true), new(new([], [])), new(new([five], [disabled])),
            new(new([five, weekly], [weekly]), Error: AntigravityError.SignedOut)
        })
        {
            view.ShowSources(pinned, reading, false, false);
            Assert.Equal(Visibility.Collapsed, view.AgyGroupRow.Visibility);
            Assert.Equal(Visibility.Collapsed, view.AgyLimitRow.Visibility);
            Assert.Equal(Visibility.Collapsed, view.AgySelectionHint.Visibility);
            Assert.Equal(Visibility.Collapsed, view.LimitDescription.Visibility);
            Assert.False(view.AgyLowestOption.IsEnabled);
        }

        var fixedWeek = pinned with { Window = DisplayedLimitPreference.Weekly };
        view.ShowSources(pinned, new(new([five with { Disabled = true }, weekly], [])), false, false);
        Assert.Equal(Strings.Get("Sources_MissingSelection"), view.AgySelectionHint.Text);
        Assert.True(view.AgyWeeklyOption.IsEnabled);
        view.ShowSources(fixedWeek, new(new([weekly], [])), false, false);
        Assert.Equal(Visibility.Collapsed, view.AgyLimitRow.Visibility);
        view.ShowSources(fixedWeek, new(new([five], [])), false, false);
        Assert.Equal(Visibility.Visible, view.AgyLimitRow.Visibility);
        Assert.True(view.AgyFiveHourOption.IsEnabled);
        Assert.False(view.AgyWeeklyOption.IsEnabled);
        Assert.Empty(changes);
        view.AgyLimitPicker.SelectedItem = view.AgyFiveHourOption;
        Assert.Equal(pinned, Assert.Single(changes));
        changes.Clear();

        var count = weekly with { RemainingFraction = null, RemainingAmount = 0 };
        var lowest = pinned with { Window = DisplayedLimitPreference.MostConstrained };
        view.ShowSources(lowest, new(new([five, count], [])), false, false);
        Assert.Equal(Visibility.Visible, view.AgyLimitRow.Visibility);
        Assert.Same(view.AgyLowestOption, view.AgyLimitPicker.SelectedItem);
        Assert.Contains(AntigravityDisplay.PeriodName(AntigravityPeriod.FiveHours), view.AgySelectionHint.Text,
            StringComparison.Ordinal);
        Assert.False(view.AgyLowestOption.IsEnabled);
        Assert.True(view.AgyWeeklyOption.IsEnabled);
        Assert.True(view.AgyFiveHourOption.IsEnabled);
        Assert.Empty(changes);
        view.SourcesChanged -= changes.Add;
    }

    private static void VerifySetup()
    {
        var choices = new List<SourcePreferences>();
        var setup = new SourceSetupView();
        setup.Completed += choices.Add;
        setup.ShowError();
        Assert.Equal(Strings.Get("Sources_SettingsError"), setup.SetupError.Text);
        Assert.False(setup.SetupDone.IsEnabled);
        Click(setup.SetupDone);
        setup.ChooseAntigravity.IsChecked = true;
        setup.ChooseCodex.IsChecked = true;
        Assert.True(setup.SetupDone.IsEnabled);
        Assert.Empty(choices);
        Click(setup.SetupDone);
        Click(setup.SetupDone);
        Assert.Equal(new SourcePreferences(true, true, QuotaSource.Antigravity), Assert.Single(choices));
        setup.ShowError();
        Assert.True(setup.IsEnabled);
        Assert.Equal(Visibility.Visible, setup.SetupError.Visibility);
        Assert.Equal(Strings.Get("Sources_SetupError"), setup.SetupError.Text);
        choices.Clear();
        setup.ChooseCodex.IsChecked = false;
        Click(setup.SetupDone);
        Assert.Equal(new SourcePreferences(false, true, QuotaSource.Antigravity), Assert.Single(choices));
        choices.Clear();
        var skip = new SourceSetupView();
        skip.Completed += choices.Add;
        Click(skip.SetupLater);
        Assert.Equal(new SourcePreferences(false, false), Assert.Single(choices));
    }

    private static void VerifyDisabledCodex(SettingsView view, SourcePreferences agy, List<SourcePreferences> changes)
    {
        var choose = 0;
        var retry = 0;
        var resets = 0;
        var selection = view.Selection;
        view.ChooseAgyRequested += () => choose++;
        view.RetryAgyRequested += () => retry++;
        view.AutoResetChanged += (_, _) => resets++;
        var reset = new AutoResetState(true, true, null, false, null);
        view.ShowAutoReset(reset, TimeFormatPreference.Automatic);
        var custom = agy with { AgyPath = Path.GetFullPath("agy.exe") };
        var missing = new AntigravityReading(Error: AntigravityError.NotFound);
        view.ShowSources(custom, missing, false, false);
        view.ShowPluginPage();
        view.RefreshSessionMonitoring(starting: true);
        view.ShowAutoReset(reset, TimeFormatPreference.Automatic);
        Assert.Null(view.ActivityDotsHost.Content);
        Assert.Equal(Visibility.Collapsed, view.CodexPluginSettings.Visibility);
        Assert.Equal(Visibility.Collapsed, view.ActivityDotsSection.Visibility);
        Assert.Equal(Visibility.Collapsed, view.RunDiagnostics.Visibility);
        Assert.Equal(Visibility.Collapsed, view.LayoutRow.Visibility);
        Assert.False(view.AutoResetOption.IsEnabled);
        view.AutoResetOption.IsChecked = true;
        Click(view.SessionMonitoringOption);
        Assert.True(view.PluginsCategory.IsChecked);
        Assert.Equal(0, resets);
        Assert.Equal([PluginOption.Overview.Id, PluginOption.TokenActivity.Id, PluginOption.UsageAnalysis.Id],
            view.DetailedSectionOptions.Children.OfType<CheckBox>()
                .Where(option => option.Visibility == Visibility.Visible).Select(option => (int)option.Tag));
        Assert.Equal(AntigravityDisplay.Problem(AntigravityError.NotFound), view.AgyStatus.Text);
        Assert.Equal(Visibility.Visible, view.AgyHelp.Visibility);
        Click(view.ChooseAgy);
        Click(view.RetryAgy);
        Click(view.ResetAgy);
        Assert.Equal(agy, Assert.Single(changes));
        changes.Clear();
        VerifyLayout(view, custom, missing);
        view.ShowSources(custom, missing with { Refreshing = true }, false, false);
        Click(view.RetryAgy);
        view.ShowSources(custom, missing, true, true);
        Assert.Equal(Visibility.Visible, view.PluginSourceError.Visibility);
        view.CodexSource.IsChecked = true;
        Assert.False(view.CodexSource.IsChecked);
        Click(view.ResetAgy);
        Click(view.ChooseAgy);
        view.ShowSources(custom.Enable(QuotaSource.Antigravity, false), missing, false, false);
        Assert.Equal(Visibility.Collapsed, view.AgyConnection.Visibility);
        Assert.Equal(Visibility.Collapsed, view.ModuleSettings.Visibility);
        Assert.Equal(Visibility.Collapsed, view.LayoutRow.Visibility);
        Assert.Equal(Visibility.Visible, view.NoSourcesHint.Visibility);
        Assert.True(view.UpdateOnStartupOption.IsEnabled);
        Click(view.RetryAgy);
        Click(view.ChooseAgy);
        Click(view.ResetAgy);
        Assert.Equal(1, choose);
        Assert.Equal(1, retry);
        Assert.Empty(changes);
        view.ShowSources(SourcePreferences.Legacy, new(), false, false);
        Assert.Null(view.ActivityDotsHost.Content);
        view.RuntimeCategory.IsChecked = true;
        Assert.IsType<ActivityHookSetupControl>(view.ActivityDotsHost.Content);
        Assert.Equal(selection, view.Selection);
        Assert.Equal(0, resets);
    }

    private static void VerifyLayout(SettingsView view, SourcePreferences preferences, AntigravityReading reading)
    {
        var original = Strings.Current.Culture;
        try
        {
            foreach (var language in new[] { "en-US", "zh-CN" })
            {
                Strings.Current.SetCulture(CultureInfo.GetCultureInfo(language));
                view.ShowSources(preferences, reading, false, false);
                var setup = new SourceSetupView();
                var size = new Size(320, 140);
                foreach (var control in new UserControl[] { setup, view })
                {
                    control.Measure(size);
                    control.Arrange(new Rect(size));
                    control.UpdateLayout();
                }
                Assert.True(setup.SetupScrollViewer.ScrollableHeight > 0);
                Assert.True(view.SettingsScrollViewer.ScrollableHeight > 0);
                Assert.Equal(Strings.Get("Sources_Done"), setup.SetupDone.Content);
                Assert.Equal(Strings.Get("Sources_ChooseAgy"), view.ChooseAgy.Content);
                Assert.Equal(AntigravityDisplay.Problem(AntigravityError.NotFound), view.AgyStatus.Text);
            }
        }
        finally
        {
            Strings.Current.SetCulture(original);
        }
    }

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
}
