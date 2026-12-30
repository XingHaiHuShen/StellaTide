using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using StellaTide.Application;
using StellaTide.Infrastructure.Settings;
using StellaTide.Infrastructure.Windows;
using StellaTide.Localization;
using StellaTide.Views.Controls;
using Orientation = System.Windows.Controls.Orientation;

namespace StellaTide.Views;

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "WPF owns the window lifecycle; the Closed handler releases the native hooks.")]
public partial class TaskbarLabelWindow : Window
{
    private readonly System.Windows.Threading.DispatcherTimer _positionTimer;
    private WindowChangeWatcher? _windowChangeWatcher;
    private readonly System.Windows.Size _designSize;
    private string _source = "Codex";
    private double? _sourceWidth;
    private ExternalMouseDownWatcher? _contextMenuDismissWatcher;
    private IntPtr _windowHandle;
    private string? _limitLabel;
    private double? _remainingPercent;
    private DateTimeOffset? _resetsAt;
    private TimeFormatPreference _timeFormatPreference;
    private bool _isClosed;
    private int _visibilityUpdateQueued;

    public TaskbarLabelWindow()
    {
        InitializeComponent();
        // WM_SIZE writes native resizes back to Width and Height. Reusing them
        // on each tick can shrink the label to a single DIP after a display change.
        _designSize = new System.Windows.Size(Width, Height);
        Strings.Current.PropertyChanged += StringsOnPropertyChanged;

#if DEBUG || ACTIVITY_PREVIEW
        ActivityPreviewMenuItem.Visibility = Visibility.Visible;
#endif

        SourceInitialized += (_, _) =>
        {
            _windowHandle = new WindowInteropHelper(this).Handle;
            TaskbarWindowInterop.ConfigureAsTaskbarOverlay(_windowHandle);
            Reposition(TaskbarWindowInterop.PrimaryTaskbar);
        };

        _positionTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _positionTimer.Tick += (_, _) => UpdateVisibilityAndPosition();

        Closed += (_, _) =>
        {
            _isClosed = true;
            HideLabel();
            _contextMenuDismissWatcher?.Dispose();
            _contextMenuDismissWatcher = null;
            Strings.Current.PropertyChanged -= StringsOnPropertyChanged;
        };
    }

    public event EventHandler? ToggleRequested;

    public event EventHandler? RefreshRequested;

    public event EventHandler? SettingsRequested;

    public event EventHandler? ActivityPreviewChanged;

    public event EventHandler? UpdateCheckRequested;

    public event EventHandler? RestartRequested;

    public event EventHandler? ExitRequested;

    public bool IsPointerOver => IsMouseOver;

    public bool IsActivityPreviewEnabled => ActivityPreviewMenuItem.IsChecked;

    public void ResetActivityPreview() => ActivityPreviewMenuItem.IsChecked = false;

    // A fullscreen app only hides the surface. Keep watching for its exit
    // until the user actually switches away from taskbar mode.
    internal bool IsWatchingWindows => _windowChangeWatcher is not null;

    public void ShowLabel()
    {
        if (_isClosed) return;
        new WindowInteropHelper(this).EnsureHandle();
        _windowChangeWatcher ??= new WindowChangeWatcher(QueueVisibilityUpdate);
        _positionTimer.Start();
        UpdateVisibilityAndPosition();
    }

    public void HideLabel()
    {
        _positionTimer.Stop();
        _windowChangeWatcher?.Dispose();
        _windowChangeWatcher = null;
        if (!_isClosed)
        {
            Hide();
        }
    }

    public void CloseLabel()
    {
        if (!_isClosed)
        {
            Close();
        }
    }

    public void SetActivityState(IReadOnlyList<CodexSessionActivity> sessions) => ActivityDots.Update(sessions);

    public void SetSystemTheme(EffectiveTheme theme)
    {
        var light = theme == EffectiveTheme.Light;
        Resources["TaskbarTextPrimaryBrush"] = ActivityBrush(CodexTurnStatus.Running);
        // The taskbar always follows Windows, even with a different panel theme.
        Resources["TaskbarActivityIdleBrush"] = Brush(light ? 0x737C88 : 0xA6ACB5);
        Resources["ActivityApprovalBrush"] = ActivityBrush(CodexTurnStatus.WaitingForApproval);
        Resources["ActivityAnswerBrush"] = ActivityBrush(CodexTurnStatus.WaitingForAnswer);
        Resources["ActivityUncertainBrush"] = ActivityBrush(CodexTurnStatus.Unknown);
        Resources["ActivityCompletedBrush"] = ActivityBrush(CodexTurnStatus.Completed);
        Resources["ActivityFailedBrush"] = ActivityBrush(CodexTurnStatus.Failed);
        Resources["TaskbarTextSecondaryBrush"] = new System.Windows.Media.SolidColorBrush(
            light
                ? System.Windows.Media.Color.FromRgb(72, 73, 78)
                : System.Windows.Media.Color.FromRgb(212, 212, 212));
        Resources["TaskbarLabelHoverBrush"] = new System.Windows.Media.SolidColorBrush(
            light
                ? System.Windows.Media.Color.FromArgb(18, 0, 0, 0)
                : System.Windows.Media.Color.FromArgb(24, 255, 255, 255));

        System.Windows.Media.SolidColorBrush ActivityBrush(CodexTurnStatus status) =>
            Brush(TaskbarActivityLayout.Color(status, dark: !light));

        static System.Windows.Media.SolidColorBrush Brush(int rgb) =>
            new(System.Windows.Media.Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    }

    public void SetTimeFormatPreference(TimeFormatPreference preference)
    {
        _timeFormatPreference = preference;
        if (_sourceWidth == null) UpdateUsage(_limitLabel, _remainingPercent, _resetsAt);
    }

    internal void ShowSource(string source, string value, string tooltip)
    {
        SetReadingHint(tooltip);
        if (_sourceWidth.HasValue && _source == source && UsageText.Text == value) return;
        _limitLabel = null;
        _remainingPercent = null;
        _resetsAt = null;
        _source = source;
        UsageText.Text = value;
        // Measure the full row directly. After a Run changes, its parent
        // Viewbox may still report the previous reading's width until layout.
        var stacked = IsStacked;
        ArrangeLabel(false);
        var available = new System.Windows.Size(double.PositiveInfinity, _designSize.Height);
        ActivityDots.Measure(available);
        LabelText.Measure(available);
        var row = LabelSurface.Padding.Left + ActivityDots.DesiredSize.Width +
            LabelText.DesiredSize.Width + LabelSurface.Padding.Right;
        var width = Math.Max(_designSize.Width, Math.Ceiling(row) + 4);
        if (stacked) ArrangeLabel(true);
        if (_sourceWidth == width) return;
        _sourceWidth = width;
        if (IsVisible) UpdateVisibilityAndPosition();
    }

    private bool IsStacked => LabelContent.Orientation == Orientation.Vertical;

    private void SetReadingHint(string hint)
    {
        LabelSurface.ToolTip = hint;
        ActivityDots.SetReadingHint(IsStacked ? hint : null);
    }

    private void ArrangeLabel(bool stacked)
    {
        LabelContent.Orientation = stacked ? Orientation.Vertical : Orientation.Horizontal;
        ActivityDots.Margin = stacked ? new Thickness(0, 0, 0, 4) : new Thickness(0, 0, 6, 0);
        SourceText.Text = stacked && UsageText.Text.Length > 0 ? "" : _source;
        Spacing.Text = stacked || UsageText.Text.Length == 0 ? "" : " ";
    }

    public void UpdateUsage(
        string? limitLabel,
        double? remainingPercent,
        DateTimeOffset? resetsAt)
    {
        if (_sourceWidth != null)
        {
            _sourceWidth = null;
            _source = "Codex";
            UsageText.Text = "--%";
            ArrangeLabel(IsStacked);
            if (IsVisible) UpdateVisibilityAndPosition();
        }
        _limitLabel = limitLabel;
        _remainingPercent = remainingPercent;
        _resetsAt = resetsAt;
        if (remainingPercent is null)
        {
            UsageText.Text = "--%";
            SetReadingHint(Strings.Get("Taskbar_UsageUnavailable"));
            return;
        }

        var value = Math.Round(Math.Clamp(remainingPercent.Value, 0d, 100d));
        UsageText.Text = $"{value:0}%";
        var label = string.IsNullOrWhiteSpace(limitLabel)
            ? "Codex"
            : UsageLabelLocalizer.Localize(limitLabel);
        if (IsStacked && label != "Codex") label = $"Codex · {label}";
        SetReadingHint(resetsAt is null
            ? Strings.Format("Taskbar_Remaining", label, value)
            : Strings.Format(
                "Taskbar_RemainingWithReset",
                label,
                value,
                TimeTextFormatter.FormatDayAndTime(
                    resetsAt.Value,
                    _timeFormatPreference)));
    }

    private void StringsOnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == "Item[]" && !_isClosed)
        {
            if (_sourceWidth == null) UpdateUsage(_limitLabel, _remainingPercent, _resetsAt);
            ActivityDots.RefreshLabels();
        }
    }

    internal bool Reposition(IntPtr taskbar)
    {
        if (_windowHandle == IntPtr.Zero) return false;
        // Measure the text before the Viewbox can shrink it to fit a short taskbar.
        if (!LabelText.IsMeasureValid)
            LabelText.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        var placement = TaskbarWindowInterop.GetPlacement(
            _windowHandle, taskbar, _sourceWidth ?? _designSize.Width, _designSize.Height,
            Math.Max(ActivityDots.Height, LabelText.DesiredSize.Height));
        return ApplyPlacement(taskbar, placement);
    }

    internal bool ApplyPlacement(IntPtr taskbar, TaskbarLabelPlacement placement)
    {
        if (placement.Bounds.IsEmpty) return false;
        if (placement.Stacked != IsStacked)
        {
            ArrangeLabel(placement.Stacked);
            if (_sourceWidth == null) UpdateUsage(_limitLabel, _remainingPercent, _resetsAt);
            else ActivityDots.SetReadingHint(IsStacked ? LabelSurface.ToolTip as string : null);
        }
        return TaskbarWindowInterop.PositionLabel(_windowHandle, taskbar, placement.Bounds);
    }

    private void UpdateVisibilityAndPosition()
    {
        if (_isClosed || !IsWatchingWindows || _windowHandle == IntPtr.Zero)
        {
            return;
        }

        // A display change can leave the hidden label on the previous primary monitor.
        var taskbar = TaskbarWindowInterop.PrimaryTaskbar;
        var reference = taskbar != IntPtr.Zero ? taskbar : _windowHandle;
        if (FullscreenWindowDetector.IsForegroundWindowFullscreenOnMonitor(reference) || !Reposition(taskbar))
        {
            if (IsVisible)
            {
                Hide();
            }

            return;
        }

        if (!IsVisible)
        {
            Show();
        }
    }

    private void QueueVisibilityUpdate()
    {
        if (Interlocked.Exchange(ref _visibilityUpdateQueued, 1) != 0)
        {
            return;
        }

        Dispatcher.BeginInvoke(
            () =>
            {
                Interlocked.Exchange(ref _visibilityUpdateQueued, 0);
                UpdateVisibilityAndPosition();
            },
            System.Windows.Threading.DispatcherPriority.Send);
    }

    private void LabelSurface_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e) =>
        ToggleRequested?.Invoke(this, EventArgs.Empty);

    private void RefreshMenuItem_OnClick(object sender, RoutedEventArgs e) =>
        RefreshRequested?.Invoke(this, EventArgs.Empty);

    private void SettingsMenuItem_OnClick(object sender, RoutedEventArgs e) =>
        SettingsRequested?.Invoke(this, EventArgs.Empty);

    private void ActivityPreviewMenuItem_OnClick(object sender, RoutedEventArgs e)
        => ActivityPreviewChanged?.Invoke(this, EventArgs.Empty);

    private void TaskbarMenu_OnOpened(object sender, RoutedEventArgs e)
    {
        _contextMenuDismissWatcher?.Dispose();
        _contextMenuDismissWatcher = new ExternalMouseDownWatcher(() =>
            Dispatcher.BeginInvoke(CloseTaskbarMenu));
    }

    private void TaskbarMenu_OnClosed(object sender, RoutedEventArgs e)
    {
        _contextMenuDismissWatcher?.Dispose();
        _contextMenuDismissWatcher = null;
    }

    private void CloseTaskbarMenu()
    {
        if (TaskbarMenu.IsOpen)
        {
            TaskbarMenu.IsOpen = false;
        }
    }

    private void CheckForUpdatesMenuItem_OnClick(object sender, RoutedEventArgs e) =>
        UpdateCheckRequested?.Invoke(this, EventArgs.Empty);

    internal void SetUpdateMenuText(string text) =>
        CheckUpdatesItem.SetCurrentValue(HeaderedItemsControl.HeaderProperty, text);

    internal void SetRestartEnabled(bool enabled) => RestartItem.IsEnabled = enabled;

    private void RestartMenuItem_OnClick(object sender, RoutedEventArgs e) =>
        RestartRequested?.Invoke(this, EventArgs.Empty);

    private void ExitMenuItem_OnClick(object sender, RoutedEventArgs e) =>
        ExitRequested?.Invoke(this, EventArgs.Empty);
}
