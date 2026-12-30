using System.Windows;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Domain;
using StellaTide.Infrastructure.Settings;
using StellaTide.Localization;
using StellaTide.Views.Controls;
using StellaTide.Views.ViewModels;

namespace StellaTide.Views;

public partial class MainWindow
{
    private bool _sourceDialogOpen;

    internal bool ViewingAntigravity => AgyView.IsVisible && _settingsView == null;

    private void WireSources()
    {
        _sources.Antigravity.Changed += AntigravityOnChanged;
        SetupView.Completed += ChangeSources;
        AgyView.SettingsRequested += OpenSources;
        AgyView.ContentHeightChanged += QueuePageFit;
        AgyView.PinRequested += (group, window) =>
        {
            if (_viewing == QuotaSource.Antigravity && _sources.Preferences.AntigravityEnabled)
                ChangeSources(_sources.Preferences.Pin(group, window));
        };
        AddHandler(UsageLimitRow.PinRequestedEvent, new RoutedEventHandler((_, e) =>
        {
            if (e is UsagePinRequestedEventArgs pin && _viewing == QuotaSource.Codex && _run != null)
            {
                e.Handled = true;
                ChangeSources(_sources.Preferences.PinCodex(pin.Window));
            }
        }));
    }

    private void AttachCodex()
    {
        _run = _sources.Codex;
        if (_run != null)
        {
            var current = _run;
            current.Activity.Changed += ActivityPluginOnChanged;
            current.Automatic.Changed += AutoResetOnChanged;
            WidgetActivityDots.MetadataReader = current.Activity.Titles;
            _quotaSubscription = current.Usage.Quota.Subscribe(model =>
            {
                if (ReferenceEquals(_run, current)) ApplyUsage(model);
            });
            DetailedView.Attach(current.Plugins);
        }
        ApplyActivityIndicatorState();
    }

    private void DetachCodex()
    {
        if (_run == null) return;
        _quotaSubscription?.Dispose();
        _quotaSubscription = null;
        DetailedView.Detach();
        _run.Activity.Changed -= ActivityPluginOnChanged;
        _run.Automatic.Changed -= AutoResetOnChanged;
        _run = null;
        WidgetActivityDots.MetadataReader = null;
        DataContext = null;
        if (!_shutdownStarted)
        {
            _isActivityPreviewEnabled = false;
            _taskbarLabel.ResetActivityPreview();
            ApplyActivityIndicatorState();
        }
    }

    private void ShowCurrentPage()
    {
        var preferences = _sources.Preferences;
        var codex = preferences.CodexEnabled && _viewing == QuotaSource.Codex;
        var agy = preferences.AntigravityEnabled && _viewing == QuotaSource.Antigravity;
        SourceTabs.Visibility = VisibleWhen(preferences.BothEnabled);
        CodexTab.IsChecked = codex;
        AgyTab.IsChecked = agy;
        SetupView.Visibility = VisibleWhen(!preferences.SetupComplete);
        NoSources.Visibility = VisibleWhen(preferences.SetupComplete && !preferences.HasAny);
        RefreshButton.Visibility = VisibleWhen(preferences.HasAny);
        DensityButton.Visibility = VisibleWhen(codex);
        CodexStatus.Visibility = VisibleWhen(codex);
        AgyStatus.Visibility = AgyView.Visibility = VisibleWhen(agy);
        CompactView.Visibility = VisibleWhen(codex && _density == WidgetDensity.Compact);
        DetailedView.Visibility = VisibleWhen(codex && _density == WidgetDensity.Detailed);
        ManageSources.Visibility = VisibleWhen(preferences.HasAny);
    }

    private static Visibility VisibleWhen(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void ViewSource(QuotaSource source)
    {
        if (!_sources.Preferences.IsEnabled(source)) return;
        _viewing = source;
        if (source == QuotaSource.Antigravity)
        {
            _sources.Antigravity.Refresh(force: false);
            RenderAntigravity();
        }
        ApplyDensity(repositionBottomEdge: true);
        RefreshPinned();
    }

    private void SourceTab_OnChecked(object sender, RoutedEventArgs e)
    {
        var source = sender == AgyTab ? QuotaSource.Antigravity : QuotaSource.Codex;
        if (source != _viewing && _sources.Preferences.BothEnabled) ViewSource(source);
    }

    private void ManageSources_OnClick(object sender, RoutedEventArgs e) => OpenSources();

    private void OpenSources()
    {
        ShowSettings();
        _settingsView?.ShowSourcesPage();
    }

    private void ShowSourceSettings()
    {
        if (_settingsView == null) return;
        _settingsView.ShowSources(_sources.Preferences, _sources.Antigravity.Current, _sources.Busy, _sources.SettingsError);
        if (_run != null) _settingsView.SetDisplayedLimitPreference(_run.Usage.DisplayedLimit);
    }

    private void ChooseAgy()
    {
        if (!_sources.Preferences.AntigravityEnabled || _sources.Busy) return;
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = Strings.Get("Sources_SelectExe"),
            Filter = Strings.Get("Sources_ChooseFilter"),
            CheckFileExists = true,
            RestoreDirectory = true
        };
        if (picker.ShowDialog(this) != true || _shutdownStarted) return;
        var preferences = _sources.Preferences;
        if (preferences.AgyPath == picker.FileName) _sources.Antigravity.Refresh();
        else ChangeSources(preferences with { AgyPath = picker.FileName });
    }

    private async void ChangeSources(SourcePreferences next)
    {
        if (!ApplySources(next)) return;
        await _sources.CompleteChangeAsync();
        if (!_shutdownStarted) ShowSourceSettings();
    }

    private bool ApplySources(SourcePreferences next)
    {
        if (_shutdownStarted || _sourceDialogOpen || _sources.Busy) return false;
        var previous = _sources.Preferences;
        if (previous == next) return true;
        if (!ConfirmDisable(previous, next) || _shutdownStarted)
        {
            ShowSourceSettings();
            return false;
        }
        if (!_sources.TryChange(next))
        {
            ShowSourceSettings();
            if (_settingsView == null)
            {
                if (!previous.SetupComplete) SetupView.ShowError();
                else System.Windows.MessageBox.Show(this, Strings.Get("Sources_PinError"),
                    Strings.Get("App_Name"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return false;
        }

        if (!previous.SetupComplete || !next.IsEnabled(_viewing)) _viewing = next.Pinned;
        if (previous.AgyPath != next.AgyPath || previous.AntigravityEnabled != next.AntigravityEnabled)
            AgyView.ResetView();
        if (_run != _sources.Codex)
        {
            // The settings page binds to the specific hook and reset services
            // for this run. Discard them even if Settings stays on screen.
            var settingsOpen = _settingsView != null;
            if (settingsOpen) CloseSettings();
            DetachCodex();
            AttachCodex();
            if (settingsOpen) OpenSources();
        }
        RenderSources();
        return true;
    }

    private bool ConfirmDisable(SourcePreferences previous, SourcePreferences next)
    {
        var disablingCodex = previous.CodexEnabled && !next.CodexEnabled;
        if (!disablingCodex && !(previous.AntigravityEnabled && !next.AntigravityEnabled)) return true;
        var prompt = Strings.Get(disablingCodex ? "Sources_OffCodex" : "Sources_OffAgy");
        if (!next.HasAny) prompt += "\n\n" + Strings.Get("Sources_NoPin");
        else if (next.Pinned != previous.Pinned)
            prompt += "\n\n" + Strings.Format("Sources_NextPin", PinnedName(next));
        _sourceDialogOpen = true;
        try
        {
            return System.Windows.MessageBox.Show(this, prompt, Strings.Get("App_Name"),
                MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
        }
        finally { _sourceDialogOpen = false; }
    }

    private void AntigravityOnChanged()
    {
        if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() =>
        {
            if (_shutdownStarted) return;
            RenderAntigravity();
            ShowSourceSettings();
            RefreshPinned();
        });
    }

    private void RenderSources()
    {
        _sources.Antigravity.SetTokenModules(TokenModules.From(_sections.Current));
        RenderAntigravity();
        ShowSourceSettings();
        RefreshPinned();
        ApplyDensity(repositionBottomEdge: true);
    }

    private void RenderAntigravity()
    {
        var reading = _sources.Antigravity.Current;
        AgyView.ShowReading(reading, _sources.Preferences, _timeFormat.Current, _sections.Current.IsEnabled(PluginOption.Overview.Id),
            TokenModules.From(_sections.Current), _sources.Antigravity.Tokens);
        AgyStatus.Text = reading.Error != null && !reading.Refreshing
            ? Strings.Get("Status_Offline") : AntigravityDisplay.Sync(reading, _timeFormat.Current);
    }

    private string PinnedName(SourcePreferences preferences)
    {
        var codex = preferences.Pinned == QuotaSource.Codex;
        var label = codex ? "Codex" : ShortGroup(preferences.Group);
        var period = codex ? _run?.Usage.PreferredLimit : preferences.Window;
        var window = Strings.Get(period switch
        {
            DisplayedLimitPreference.Weekly => "Sources_Weekly",
            DisplayedLimitPreference.MostConstrained => "Sources_Minimum",
            _ => "Sources_FiveHours"
        });
        return $"{label} · {window}";
    }

    private static string ShortGroup(AntigravityGroup group) =>
        group == AntigravityGroup.Gemini ? "Gemini" : Strings.Get("Sources_Shared");

    private void RefreshPinned()
    {
        var preferences = _sources.Preferences;
        var codex = _run?.Usage;
        var pinCodex = preferences.CodexEnabled && preferences.Pinned == QuotaSource.Codex;
        UsageLimitRow.SetPinnedWindow(this, pinCodex ? codex?.PreferredLimit : null);
        var reading = _sources.Antigravity.Current;
        var updated = _viewing == QuotaSource.Codex ? codex?.Current.UpdatedText :
            AntigravityDisplay.Sync(reading, _timeFormat.Current);
        RefreshButton.ToolTip = Strings.Get("Main_RefreshUsage") + (updated == null ? "" : "\n" + updated);
        var footer = preferences.HasAny ? $"{Strings.Get("Sources_Pinned")} · {PinnedName(preferences)}" : "";
        if (pinCodex && codex != null)
        {
            var value = codex.Current;
            _trayIcon.UpdateUsage(value.HeadlineRemainingPercent);
            _taskbarLabel.UpdateUsage(codex.TaskbarLabel, value.HeadlineRemainingPercent, value.HeadlineResetsAt);
            if (codex.PreferredLimit != codex.DisplayedLimit && value.HeadlineRemainingPercent.HasValue)
                footer += Strings.Get(codex.DisplayedLimit == DisplayedLimitPreference.Weekly
                    ? "Sources_ShowingWeekly" : "Sources_ShowingFiveHours");
        }
        else if (preferences.Pinned == QuotaSource.Antigravity && preferences.AntigravityEnabled)
        {
            var periods = AntigravityDisplay.Periods(reading, preferences);
            var selected = periods.Selected;
            var label = ShortGroup(preferences.Group);
            var value = AntigravityDisplay.Value(selected);
            var hint = selected == null
                ? Strings.Get("Sources_NoData")
                : $"{AntigravityDisplay.PeriodName(selected.Period)} · {value}";
            var tooltip = $"Antigravity · {AntigravityDisplay.GroupName(preferences.Group)} · {hint}";
            if (selected?.ResetsAt is { } at)
                tooltip += " · " + TimeTextFormatter.FormatDayAndTime(at.ToLocalTime(), _timeFormat.Current);
            _trayIcon.UpdateUsage(selected?.RemainingFraction * 100, tooltip);
            if (periods.IsFallback)
                footer += Strings.Get(selected?.Period == AntigravityPeriod.Weekly
                    ? "Sources_ShowingWeekly" : "Sources_ShowingFiveHours");
            if (preferences.Window == DisplayedLimitPreference.FiveHour && selected?.Period == AntigravityPeriod.Weekly)
                label += " " + Strings.Get("Sources_ShortWeekly");
            _taskbarLabel.ShowSource(label, value, tooltip);
            if (selected == null && (reading.Error != null || reading.Quota != null))
                footer += Strings.Get("Sources_Unavailable");
        }
        else
        {
            _trayIcon.UpdateUsage(null, Strings.Get("App_Name"));
            _taskbarLabel.ShowSource(Strings.Get("Sources_Brand"), "", Strings.Get("Sources_SetupTitle"));
        }
        FooterText.Text = footer;
        FooterText.ToolTip = footer.Length > 0 ? footer + "\n" + updated : null;
    }
}
