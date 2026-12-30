using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using StellaTide.Application;
using StellaTide.Views.ViewModels;

namespace StellaTide.Views.Controls;

internal sealed class UsagePinRequestedEventArgs(DisplayedLimitPreference window)
    : RoutedEventArgs(UsageLimitRow.PinRequestedEvent)
{
    internal DisplayedLimitPreference Window { get; } = window;
}

public partial class UsageLimitRow : System.Windows.Controls.UserControl
{
    internal static readonly RoutedEvent PinRequestedEvent = EventManager.RegisterRoutedEvent(
        "PinRequested", RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(UsageLimitRow));

    private static readonly DependencyProperty PinnedWindowProperty = DependencyProperty.RegisterAttached(
        "PinnedWindow", typeof(DisplayedLimitPreference?), typeof(UsageLimitRow),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits, OnPinChanged));

    public static readonly DependencyProperty AllowPinProperty = DependencyProperty.Register(
        nameof(AllowPin), typeof(bool), typeof(UsageLimitRow), new PropertyMetadata(false, OnPinChanged));

    internal static void SetPinnedWindow(DependencyObject host, DisplayedLimitPreference? window) =>
        host.SetValue(PinnedWindowProperty, window);

    public bool AllowPin
    {
        get => (bool)GetValue(AllowPinProperty);
        set => SetValue(AllowPinProperty, value);
    }

    public static readonly System.Windows.DependencyProperty ShowWeeklyReferenceProperty =
        System.Windows.DependencyProperty.Register(
            nameof(ShowWeeklyReference), typeof(bool), typeof(UsageLimitRow),
            new System.Windows.PropertyMetadata(false));

    public static readonly DependencyProperty ShowLiveResetCountdownProperty =
        DependencyProperty.Register(
            nameof(ShowLiveResetCountdown), typeof(bool), typeof(UsageLimitRow),
            new PropertyMetadata(false, (control, _) => ((UsageLimitRow)control).UpdateResetCountdown()));

    private static readonly DependencyPropertyKey ResetDeadlineReachedPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(ResetDeadlineReached), typeof(bool), typeof(UsageLimitRow), new PropertyMetadata(false));

    public static readonly DependencyProperty ResetDeadlineReachedProperty =
        ResetDeadlineReachedPropertyKey.DependencyProperty;

    private DispatcherTimer? _resetCountdownTimer;
    private TimeSpan _displayedRemaining;

    public bool ShowWeeklyReference
    {
        get => (bool)GetValue(ShowWeeklyReferenceProperty);
        set => SetValue(ShowWeeklyReferenceProperty, value);
    }

    public UsageLimitRow()
    {
        InitializeComponent();
        // A gap narrower than the bar's height has smaller end caps. Clip those to the full track too.
        ReferenceGap.SizeChanged += (_, e) =>
        {
            var radius = ReferenceStripes.CornerRadius.TopLeft;
            ReferenceGap.Clip = new RectangleGeometry(new Rect(e.NewSize), radius, radius);
        };
        Loaded += (_, _) => UpdateResetCountdown();
        IsVisibleChanged += (_, _) => UpdateResetCountdown();
        DataContextChanged += (_, _) =>
        {
            UpdatePin();
            UpdateResetCountdown();
        };
        Unloaded += (_, _) => _resetCountdownTimer?.Stop();
    }

    public bool ShowLiveResetCountdown
    {
        get => (bool)GetValue(ShowLiveResetCountdownProperty);
        set => SetValue(ShowLiveResetCountdownProperty, value);
    }

    public bool ResetDeadlineReached => (bool)GetValue(ResetDeadlineReachedProperty);
    internal bool IsCountingDown => _resetCountdownTimer?.IsEnabled == true;

    private static void OnPinChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is UsageLimitRow row) row.UpdatePin();
    }

    private void UpdatePin()
    {
        if (AllowPin && DataContext is UsageLimitViewModel { PinWindow: { } period } model)
        {
            WindowPin.Visibility = Visibility.Visible;
            WindowPin.Label = model.Label;
            WindowPin.IsPinned = (DisplayedLimitPreference?)GetValue(PinnedWindowProperty) == period;
        }
        else
        {
            WindowPin.Visibility = Visibility.Collapsed;
        }
    }

    private void Pin_OnClick(object sender, RoutedEventArgs e)
    {
        if (AllowPin && DataContext is UsageLimitViewModel { PinWindow: { } period } && !WindowPin.IsPinned)
            RaiseEvent(new UsagePinRequestedEventArgs(period));
    }

    private void UpdateResetCountdown() => UpdateResetCountdown(DateTimeOffset.Now, timerTick: false);

    internal void UpdateResetCountdown(DateTimeOffset now, bool timerTick)
    {
        var model = DataContext as UsageLimitViewModel;
        var remaining = model?.ResetsAt - now;
        // Check the wall clock every second for jumps and resume. A new model,
        // format or visibility change always refreshes the text immediately.
        if (timerTick && remaining is { } interval &&
            UsageTextFormatter.CanReusePreciseCountdown(_displayedRemaining, interval)) return;
        _displayedRemaining = remaining ?? TimeSpan.Zero;
        var text = ShowLiveResetCountdown
            ? model?.FormatResetText(now, preciseCountdown: true)
            : model?.ResetText;
        if (ResetStatusLabel.Text != text)
        {
            ResetStatusLabel.Text = text;
        }

        var deadlineReached = ShowLiveResetCountdown && remaining <= TimeSpan.Zero;
        if (ResetDeadlineReached != deadlineReached)
        {
            SetValue(ResetDeadlineReachedPropertyKey, deadlineReached);
        }

        if (IsLoaded && IsVisible && ShowLiveResetCountdown && remaining > TimeSpan.Zero)
        {
            if (_resetCountdownTimer is null)
            {
                _resetCountdownTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromSeconds(1)
                };
                _resetCountdownTimer.Tick += (_, _) => UpdateResetCountdown(DateTimeOffset.Now, timerTick: true);
            }
            _resetCountdownTimer.Start();
        }
        else
        {
            _resetCountdownTimer?.Stop();
        }
    }
}
