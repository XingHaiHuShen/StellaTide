using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Views.ViewModels;

namespace StellaTide.Views.Controls;

public partial class AntigravityUsageView : System.Windows.Controls.UserControl
{
    private readonly DispatcherTimer _countdown = new(DispatcherPriority.Background);
    private readonly ContentControl[] _meters;
    private (TokenActivitySummary? Activity, string? Language) _displayedChart;
    private bool _defaultThirdParty;
    private bool _manualGemini;
    private bool _manualThirdParty;

    public AntigravityUsageView()
    {
        InitializeComponent();
        _meters = [GeminiFiveHour, GeminiWeekly, ThirdPartyFiveHour, ThirdPartyWeekly];
        Gemini.Expanded += (_, _) => _manualGemini = true;
        Gemini.Collapsed += (_, _) => _manualGemini = true;
        ThirdParty.Expanded += (_, _) => _manualThirdParty = true;
        ThirdParty.Collapsed += (_, _) => _manualThirdParty = true;
        _countdown.Tick += (_, _) => UpdateCountdown(DateTimeOffset.Now);
        QuotaScrollViewer.ScrollChanged += (_, e) =>
        {
            if (IsVisible && e.ExtentHeightChange != 0) ContentHeightChanged?.Invoke();
        };
        IsVisibleChanged += (_, _) => UpdateCountdown(DateTimeOffset.Now);
        Unloaded += (_, _) => _countdown.Stop();
    }

    internal event Action<AntigravityGroup, DisplayedLimitPreference>? PinRequested;
    internal event Action? SettingsRequested;
    internal event Action? ContentHeightChanged;
    internal double ContentHeight => QuotaScrollViewer.ExtentHeight +
        QuotaScrollViewer.Margin.Top + QuotaScrollViewer.Margin.Bottom;

    internal bool HideScrollBars
    {
        get => QuotaScrollViewer.VerticalScrollBarVisibility == ScrollBarVisibility.Hidden;
        set => QuotaScrollViewer.VerticalScrollBarVisibility = value ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
    }

    internal void ResetView()
    {
        QuotaScrollViewer.ScrollToTop();
        _manualGemini = _manualThirdParty = false;
        ApplyDisclosure();
    }

    private void ApplyDisclosure()
    {
        Apply(Gemini, !_defaultThirdParty, ref _manualGemini);
        Apply(ThirdParty, _defaultThirdParty, ref _manualThirdParty);

        static void Apply(Expander group, bool expanded, ref bool manual)
        {
            if (manual) return;
            group.IsExpanded = expanded;
            // Expanded and Collapsed also fire synchronously for programmatic changes.
            manual = false;
        }
    }

    internal void ShowReading(
        AntigravityReading reading, SourcePreferences preferences, TimeFormatPreference timeFormat, bool showOverview,
        TokenModules modules = default, TokenReadings tokens = default)
    {
        if (!preferences.AntigravityEnabled) modules = default;
        var showingTokens = ShowTokens(modules, tokens.For(QuotaSource.Antigravity));
        var quota = showOverview && preferences.AntigravityEnabled && reading.Error is null ? reading.Quota : null;
        var gemini = quota is { Gemini.Count: > 0 };
        var thirdParty = quota is { ThirdParty.Count: > 0 };
        _defaultThirdParty = AntigravityDisplay.ExpandThirdParty(quota);
        ApplyDisclosure();

        var now = DateTimeOffset.Now;
        SetMeter(GeminiFiveHour, AntigravityGroup.Gemini, AntigravityPeriod.FiveHours);
        SetMeter(GeminiWeekly, AntigravityGroup.Gemini, AntigravityPeriod.Weekly);
        SetMeter(ThirdPartyFiveHour, AntigravityGroup.ThirdParty, AntigravityPeriod.FiveHours);
        SetMeter(ThirdPartyWeekly, AntigravityGroup.ThirdParty, AntigravityPeriod.Weekly);
        Gemini.Visibility = gemini ? Visibility.Visible : Visibility.Collapsed;
        ThirdParty.Visibility = thirdParty ? Visibility.Visible : Visibility.Collapsed;
        Divider.Visibility = gemini && thirdParty ? Visibility.Visible : Visibility.Collapsed;
        QuotaCard.Visibility = gemini || thirdParty ? Visibility.Visible : Visibility.Collapsed;

        // The shell already shows sync status. Keep the visible meters in place during a refresh.
        var waiting = showOverview && reading.Refreshing && quota is not { HasBuckets: true };
        var message = waiting ? Strings.Get("SourceHome_Refresh") :
            reading.Error is { } error ? AntigravityDisplay.Problem(error) :
            !showOverview && showingTokens ? null :
            !showOverview ? Strings.Get(modules.Activity ? "DetailPlugins_NoData" : "SourceHome_OverviewOff") :
            quota is not { HasBuckets: true } ? Strings.Get("SourceHome_Empty") :
            preferences.Pinned == QuotaSource.Antigravity && AntigravityDisplay.Selected(reading, preferences) is null
                ? Strings.Get("SourceHome_SelectAnother") : null;
        Message.Text = message;
        Notice.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        OpenSettings.Visibility = waiting ? Visibility.Collapsed : Visibility.Visible;
        UpdateCountdown(now);

        void SetMeter(ContentControl host, AntigravityGroup group, AntigravityPeriod period)
        {
            var bucket = quota?.GetBuckets(group).FirstOrDefault(b => b.Period == period);
            // A temporary weekly fallback never changes the pin the user chose.
            var pinned = preferences.Pinned == QuotaSource.Antigravity && preferences.Group == group &&
                preferences.Window == WindowFor(period);
            host.Content = bucket is null ? null : new Meter(group, bucket, pinned, timeFormat, now);
        }
    }

    private bool ShowTokens(TokenModules modules, TokenReadings tokens)
    {
        // Quota refreshes must not replace the bars or dismiss a hovered day's tooltip.
        var activity = modules.Activity ? tokens.Activity : null;
        var language = Strings.Current.Culture.Name;
        if (_displayedChart != (activity, language))
        {
            if (activity is null) Clear(ActivityHost);
            else
            {
                if (ActivityHost.Child is not DetailedTokenActivitySection chart)
                    ActivityHost.Child = chart = new DetailedTokenActivitySection();
                chart.DataContext = new TokenActivityViewModel(activity, tokens.Source);
            }
            _displayedChart = (activity, language);
        }

        if (modules.Analysis)
        {
            if (AnalysisHost.Child is not DetailedUsageAnalysisSection section)
                AnalysisHost.Child = section = new DetailedUsageAnalysisSection(QuotaSource.Antigravity);
            section.ShowReading(tokens.Analysis);
        }
        else Clear(AnalysisHost);

        var showingTokens = activity is not null || modules.Analysis;
        QuotaCard.Margin = showingTokens ? new Thickness(0, 0, 0, 10) : default;
        return showingTokens;

        static void Clear(Decorator host)
        {
            if (host.Child is not FrameworkElement section) return;
            section.DataContext = null;
            host.Child = null;
        }
    }

    private static DisplayedLimitPreference WindowFor(AntigravityPeriod period) =>
        period == AntigravityPeriod.FiveHours ? DisplayedLimitPreference.FiveHour : DisplayedLimitPreference.Weekly;

    private void Pin_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is UsagePinButton { DataContext: Meter { CanPin: true, IsPinned: false } meter })
            PinRequested?.Invoke(meter.Group, WindowFor(meter.Bucket.Period));
    }

    private void Settings_OnClick(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    private void Reference_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var radius = ((CornerRadius)FindResource("UsageProgressRadius")).TopLeft;
        ((Grid)sender).Clip = new RectangleGeometry(new Rect(e.NewSize), radius, radius);
    }

    private void UpdateCountdown(DateTimeOffset now)
    {
        _countdown.Stop();
        if (!IsVisible) return;

        var delay = TimeSpan.MaxValue;
        foreach (var host in _meters)
        {
            if (host.Content is not Meter { Bucket: { Available: true, ResetsAt: { } reset } } meter) continue;
            if (meter.Now != now && meter.Now < reset)
                host.Content = new Meter(meter.Group, meter.Bucket, meter.IsPinned, meter.TimeFormat, now);
            if (reset <= now) continue;

            // The formatter displays whole minutes. Wake at the next change, including expiry.
            var remaining = reset - now;
            var next = remaining < TimeSpan.FromMinutes(1)
                ? remaining : TimeSpan.FromTicks(remaining.Ticks % TimeSpan.TicksPerMinute + TimeSpan.TicksPerSecond);
            if (next < delay) delay = next;
        }
        if (delay == TimeSpan.MaxValue) return;
        _countdown.Interval = delay;
        _countdown.Start();
    }

    private sealed record Meter(
        AntigravityGroup Group, AntigravityBucket Bucket, bool IsPinned, TimeFormatPreference TimeFormat, DateTimeOffset Now)
    {
        private WeeklyUsage? Weekly { get; } = AntigravityDisplay.Weekly(Bucket, Now);
        public bool CanPin => Bucket.Available;
        public string Period => AntigravityDisplay.PeriodName(Bucket.Period);
        public string Label => $"{AntigravityDisplay.GroupName(Group)} · {Period}";
        public string Value => AntigravityDisplay.Value(Bucket);
        public string Remaining => Strings.Format("SourceHome_Remaining", Label, Value);
        public string Reset => Bucket.Disabled ? Strings.Get("SourceHome_Disabled") :
            !Bucket.Available ? Strings.Get("SourceHome_Missing") : AntigravityDisplay.Reset(Bucket, Now, TimeFormat);
        public bool HasPercentage => Bucket.Available && Bucket.RemainingFraction.HasValue;
        public double Percent => (Bucket.RemainingFraction ?? 0) * 100d;
        public bool IsNormal => Percent > 25;
        public SolidColorBrush ProgressBrush => UsageLimitViewModel.CreateProgressBrush(Percent);
        public bool HasComparison => Weekly.HasValue;
        public string? Comparison => Weekly is { } week ? Strings.Format("Usage_WeeklyComparison",
            week.RoundedUsedPercent, week.RoundedReferenceUsedPercent) : null;
        public string? MarginText => Weekly is { } week ? Strings.Format("Usage_WeeklyMargin", week.Margin) : null;

        // These bars show remaining quota. Mirror the used-quota gap around the center.
        private double Reference => Weekly?.ReferenceRemainingPercent ?? Percent;
        public GridLength GapLeading => new(Math.Min(Percent, Reference), GridUnitType.Star);
        public GridLength GapWidth => new(Math.Abs(Percent - Reference), GridUnitType.Star);
        public GridLength GapTrailing => new(100 - Math.Max(Percent, Reference), GridUnitType.Star);
    }
}
