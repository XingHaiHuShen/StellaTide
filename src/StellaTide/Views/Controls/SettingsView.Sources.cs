using System.Windows;
using System.Windows.Controls;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Views.ViewModels;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;

namespace StellaTide.Views.Controls;

public partial class SettingsView
{
    private SourcePreferences _sources = SourcePreferences.Legacy;

    internal event Action<SourcePreferences>? SourcesChanged;
    internal event Action? ChooseAgyRequested;
    internal event Action? RetryAgyRequested;

    internal void ShowSourcesPage()
    {
        CloseOpenPicker();
        ShowPluginPage();
        SettingsScrollViewer.ScrollToTop();
        Dispatcher.InvokeAsync(() =>
        {
            if (CodexSource.IsVisible && CodexSource.IsEnabled) CodexSource.Focus();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    internal void ShowSources(SourcePreferences preferences, AntigravityReading reading, bool busy, bool settingsError)
    {
        var wasEnabled = _sources.CodexEnabled;
        _sources = preferences;
        var previous = _suppressChangeEvents;
        _suppressChangeEvents = true;
        try
        {
            var codex = preferences.CodexEnabled;
            var agy = preferences.AntigravityEnabled;
            var pinCodex = codex && preferences.Pinned == QuotaSource.Codex;
            var pinAgy = agy && preferences.Pinned == QuotaSource.Antigravity;
            PluginSourceError.Visibility = GeneralSourceError.Visibility = Shown(settingsError);
            FinishSetupHint.Visibility = Shown(!preferences.SetupComplete);
            NoSourcesHint.Visibility = Shown(preferences.SetupComplete && !preferences.HasAny);
            SourcesCard.IsEnabled = preferences.SetupComplete && !busy;
            SourcesCard.Opacity = SourcesCard.IsEnabled ? 1 : 0.65;
            CodexSource.IsChecked = codex;
            AgySource.IsChecked = agy;
            CodexStatus.Visibility = Shown(codex);
            CodexPinned.Visibility = CodexLimitRow.Visibility = Shown(pinCodex);
            AgyPinned.Visibility = Shown(pinAgy);
            LayoutRow.Visibility = Shown(codex);
            PinnedSourceRow.Visibility = Shown(preferences.BothEnabled);
            PinnedSourcePicker.IsEnabled = !busy && preferences.BothEnabled;
            PinnedSourcePicker.SelectedItem = pinAgy ? PinAntigravity : PinCodex;
            DisplayedLimitPicker.IsEnabled = !busy && pinCodex;
            ShowAntigravityOptions(reading, pinAgy, busy);
            LimitDescription.Visibility = Shown(codex || AgyGroupRow.Visibility == Visibility.Visible ||
                AgyLimitRow.Visibility == Visibility.Visible);
            ShowAntigravityConnection(reading);
            ShowModuleOptions(busy);

            CodexPluginSettings.Visibility = ActivityDotsSection.Visibility = RunDiagnostics.Visibility = Shown(codex);
            CodexPluginSettings.IsEnabled = ActivityDotsSection.IsEnabled = RunDiagnostics.IsEnabled = codex && !busy;
            if (!codex)
            {
                // A collapsed hook control still queries the CLI on Loaded.
                ActivityDotsHost.Content = null;
                HookDetailsToggle.IsChecked = false;
                _autoReset = null;
                AutoResetOption.IsChecked = AutoResetOption.IsEnabled = false;
                AutoResetDescription.Text = string.Empty;
            }
            else if (!wasEnabled) RefreshSessionMonitoring();
        }
        finally
        {
            _suppressChangeEvents = previous;
        }
    }

    private static Visibility Shown(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void ShowModuleOptions(bool busy)
    {
        var any = false;
        var children = DetailedSectionOptions.Children;
        for (var i = 0; i < children.Count; i++)
        {
            if (children[i] is not CheckBox { Tag: int id } option) continue;
            var visible = _sources.CodexEnabled || (_sources.AntigravityEnabled && id == PluginOption.Overview.Id);
            if (i > 0) children[i - 1].Visibility = Shown(any && visible);
            option.Visibility = Shown(visible);
            option.IsEnabled = visible && !busy;
            option.IsChecked = Selection.IsEnabled(id);
            any |= visible;
        }
        ModuleSettings.Visibility = Shown(any);
    }

    private void ShowAntigravityConnection(AntigravityReading reading)
    {
        AgyConnection.Visibility = Shown(_sources.AntigravityEnabled);
        AgyConnection.IsEnabled = _sources.AntigravityEnabled && !reading.Refreshing;
        AgyCustomPath.Visibility = ResetAgy.Visibility = Shown(_sources.AgyPath is not null);
        AgyHelp.Visibility = Shown(!reading.Refreshing && reading.Error is AntigravityError.NotFound or AntigravityError.Untrusted);
        AgyStatus.SetResourceReference(TextBlock.ForegroundProperty,
            reading.Error.HasValue && !reading.Refreshing ? "NoticeForegroundBrush" : "TextSecondary");
        AgyStatus.Text = !_sources.AntigravityEnabled ? string.Empty :
            reading.Refreshing ? Strings.Get("Sources_Checking") : AntigravityDisplay.Sync(reading, SelectedTimeFormat);
    }

    private void ShowAntigravityOptions(AntigravityReading reading, bool pinned, bool busy)
    {
        var quota = pinned && reading.Error is null ? reading.Quota : null;
        var gemini = _sources.Group == AntigravityGroup.Gemini;
        var hasGemini = quota?.Gemini.Any(b => b.Available) == true;
        var hasThirdParty = quota?.ThirdParty.Any(b => b.Available) == true;
        // A single alternative is still useful when the saved choice is missing.
        var showGroup = gemini ? hasThirdParty : hasGemini;
        AgyGroupRow.Visibility = Shown(showGroup);
        AgyGroupPicker.IsEnabled = showGroup && !busy;
        GeminiOption.IsEnabled = hasGemini;
        ThirdPartyOption.IsEnabled = hasThirdParty;
        AgyGroupPicker.SelectedItem = gemini ? GeminiOption : ThirdPartyOption;

        var buckets = quota?.GetBuckets(_sources.Group);
        var five = buckets?.FirstOrDefault(b => b.Available && b.Period == AntigravityPeriod.FiveHours);
        var weekly = buckets?.FirstOrDefault(b => b.Available && b.Period == AntigravityPeriod.Weekly);
        var comparable = five?.RemainingFraction != null && weekly?.RemainingFraction != null;
        var showPeriod = (five != null && _sources.Window != DisplayedLimitPreference.FiveHour) ||
                         (weekly != null && _sources.Window != DisplayedLimitPreference.Weekly);
        AgyLimitRow.Visibility = Shown(showPeriod);
        AgyLimitPicker.IsEnabled = showPeriod && !busy;
        AgyFiveHourOption.IsEnabled = five != null;
        AgyWeeklyOption.IsEnabled = weekly != null;
        AgyLowestOption.IsEnabled = comparable;
        AgyFiveHourOption.Visibility = Shown(five != null || _sources.Window == DisplayedLimitPreference.FiveHour);
        AgyWeeklyOption.Visibility = Shown(weekly != null || _sources.Window == DisplayedLimitPreference.Weekly);
        AgyLowestOption.Visibility = Shown(comparable || _sources.Window == DisplayedLimitPreference.MostConstrained);
        AgyLimitPicker.SelectedItem = _sources.Window switch
        {
            DisplayedLimitPreference.Weekly => AgyWeeklyOption,
            DisplayedLimitPreference.MostConstrained => AgyLowestOption,
            _ => AgyFiveHourOption
        };

        // Never save a temporary fallback or silently move to a different model group.
        var hint = !showGroup && !showPeriod ? string.Empty :
            AntigravityDisplay.Selected(reading, _sources) switch
            {
                null => Strings.Get("Sources_MissingSelection"),
                { } actual when (_sources.Window == DisplayedLimitPreference.FiveHour && five == null) ||
                    (_sources.Window == DisplayedLimitPreference.MostConstrained && !comparable) =>
                    Strings.Format("Sources_Fallback", AntigravityDisplay.PeriodName(actual.Period)),
                _ => string.Empty
            };
        SetMessage(AgySelectionHint, hint);
    }

    private void Source_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressChangeEvents) return;
        var option = (CheckBox)sender;
        var source = sender == CodexSource ? QuotaSource.Codex : QuotaSource.Antigravity;
        var enabled = _sources.IsEnabled(source);
        if (option.IsChecked == enabled) return;
        // UI Automation toggles without Click. Restore the confirmed state until the host saves.
        option.IsChecked = enabled;
        if (SourcesCard.IsEnabled) SourcesChanged?.Invoke(_sources.Enable(source, !enabled));
    }

    private void SourcePicker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressChangeEvents || sender is not ComboBox { IsEnabled: true } picker ||
            picker.SelectedItem is not ComboBoxItem { IsEnabled: true } item) return;
        SourcePreferences next;
        if (picker == PinnedSourcePicker)
            next = _sources.Pin(item == PinCodex ? QuotaSource.Codex : QuotaSource.Antigravity);
        else if (picker == AgyGroupPicker)
            next = _sources.Pin(item == GeminiOption ? AntigravityGroup.Gemini : AntigravityGroup.ThirdParty, _sources.Window);
        else
            next = _sources.Pin(_sources.Group, item == AgyWeeklyOption ? DisplayedLimitPreference.Weekly :
                item == AgyLowestOption ? DisplayedLimitPreference.MostConstrained : DisplayedLimitPreference.FiveHour);
        if (next != _sources) SourcesChanged?.Invoke(next);
    }

    private void ChooseAgy_OnClick(object sender, RoutedEventArgs e)
    {
        if (_sources.AntigravityEnabled && ChooseAgy.IsEnabled) ChooseAgyRequested?.Invoke();
    }

    private void RetryAgy_OnClick(object sender, RoutedEventArgs e)
    {
        if (_sources.AntigravityEnabled && RetryAgy.IsEnabled) RetryAgyRequested?.Invoke();
    }

    private void ResetAgy_OnClick(object sender, RoutedEventArgs e)
    {
        if (_sources.AntigravityEnabled && ResetAgy.IsEnabled && _sources.AgyPath is not null)
            SourcesChanged?.Invoke(_sources with { AgyPath = null });
    }
}
