using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using StellaTide.Views.ViewModels;

namespace StellaTide.Views.Controls;

public partial class UsageLimitRow : System.Windows.Controls.UserControl
{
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
        DataContextChanged += (_, _) => UpdateResetCountdown();
        Unloaded += (_, _) => _resetCountdownTimer?.Stop();
    }

    public bool ShowLiveResetCountdown
    {
        get => (bool)GetValue(ShowLiveResetCountdownProperty);
        set => SetValue(ShowLiveResetCountdownProperty, value);
    }

    public bool ResetDeadlineReached => (bool)GetValue(ResetDeadlineReachedProperty);

    private void UpdateResetCountdown()
    {
        var model = DataContext as UsageLimitViewModel;
        var now = DateTimeOffset.Now;
        var reset = model?.ResetsAt;
        var text = ShowLiveResetCountdown
            ? model?.FormatResetText(now, preciseCountdown: true)
            : model?.ResetText;
        if (ResetStatusLabel.Text != text)
        {
            ResetStatusLabel.Text = text;
        }

        var deadlineReached = ShowLiveResetCountdown && reset <= now;
        if (ResetDeadlineReached != deadlineReached)
        {
            SetValue(ResetDeadlineReachedPropertyKey, deadlineReached);
        }

        if (IsLoaded && IsVisible && ShowLiveResetCountdown && reset > now)
        {
            if (_resetCountdownTimer is null)
            {
                _resetCountdownTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromSeconds(1)
                };
                _resetCountdownTimer.Tick += (_, _) => UpdateResetCountdown();
            }
            _resetCountdownTimer.Start();
        }
        else
        {
            _resetCountdownTimer?.Stop();
        }
    }
}
