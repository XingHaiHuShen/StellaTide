using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using StellaTide.Application;
using StellaTide.Localization;
using StellaTide.Views.ViewModels;

namespace StellaTide.Views.Controls;

public partial class SessionActivityIndicator : System.Windows.Controls.UserControl
{
    private const int MaximumDots = 6;
    private readonly record struct TitleTarget(string SessionId, string TurnId, bool SideChat);
    private readonly Dictionary<string, ContentControl> _dots = new(StringComparer.Ordinal);
    private CodexSessionActivity[] _sessions = [];
    private readonly SessionActivityDetails _details = new();
    private readonly DispatcherTimer _hover = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _age = new() { Interval = TimeSpan.FromSeconds(1) };
    private FrameworkElement? _pendingTarget;
    private TitleTarget[] _requested = [];
    private readonly Dictionary<string, CodexSessionMetadata> _metadata = new(StringComparer.Ordinal);
    private CancellationTokenSource? _metadataRequest;

    internal ICodexSessionMetadataReader? MetadataReader
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            CloseDetails();
            field = value;
        }
    }
    internal bool HideScrollBars
    {
        set => DetailScroll.VerticalScrollBarVisibility = value
            ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
    }

    public SessionActivityIndicator()
    {
        InitializeComponent();
        _hover.Tick += (_, _) =>
        {
            _hover.Stop();
            if (_pendingTarget is { IsMouseOver: true } target && IsVisible)
            {
                DetailPopup.PlacementTarget = target;
                RefreshDetails();
            }
            else if (!DetailPopup.Child.IsMouseOver)
            {
                CloseDetails();
            }
        };
        _age.Tick += (_, _) => RefreshDetails();
        PropertyChangedEventManager.AddHandler(Strings.Current, OnLanguageChanged, "Item[]");
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                SystemParameters.StaticPropertyChanged += OnAnimationPreferenceChanged;
            }
            else
            {
                CloseDetails();
                SystemParameters.StaticPropertyChanged -= OnAnimationPreferenceChanged;
            }
            RefreshAnimations();
        };
    }

    public void Update(IReadOnlyList<CodexSessionActivity> sessions)
    {
        _sessions = TaskbarActivityLayout.DisplaySessions(sessions);
        _details.Update(_sessions, DateTimeOffset.UtcNow);
        // Keep each color represented, even if an error occurs beyond the first six.
        var visible = _sessions.DistinctBy(s => s.DotStatus).Concat(_sessions)
            .Select(s => s.SessionId).Distinct(StringComparer.Ordinal)
            .Take(MaximumDots).ToHashSet(StringComparer.Ordinal);

        foreach (var fading in Dots.Children.Cast<ContentControl>().Where(d => !d.IsHitTestVisible).ToArray())
        {
            Dots.Children.Remove(fading);
        }
        var fade = visible.Count < _dots.Count && visible.All(_dots.ContainsKey) && CanAnimate;
        foreach (var (id, dot) in _dots.ToArray())
        {
            if (!visible.Contains(id))
            {
                _dots.Remove(id);
                RemoveDot(dot, fade);
            }
        }

        var index = 0;
        foreach (var session in _sessions.Where(s => visible.Contains(s.SessionId)))
        {
            if (!_dots.TryGetValue(session.SessionId, out var dot))
            {
                dot = new ContentControl
                {
                    Focusable = false,
                    ContentTemplate = (DataTemplate)Resources["ActivityDot"]
                };
                dot.MouseEnter += OnDetailEnter;
                dot.MouseLeave += OnDetailLeave;
                Dots.Children.Insert(index, dot);
                _dots.Add(session.SessionId, dot);
            }
            else if (!fade && Dots.Children[index] != dot)
            {
                Dots.Children.Remove(dot);
                Dots.Children.Insert(index, dot);
            }
            if (!Equals(dot.Content, session.DotStatus))
            {
                dot.Content = session.DotStatus;
                dot.RenderTransform = Transform.Identity;
                SetBreathing(dot, index);
                if (session.Status == CodexTurnStatus.Completed && CanAnimate)
                {
                    Pulse(dot);
                }
            }
            index++;
        }

        var extra = _sessions.Length - _dots.Count;
        OverflowCount.Text = extra > 0 ? $"+{extra}" : string.Empty;
        OverflowCount.Visibility = extra > 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshLabels();
        Visibility = Dots.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static void Pulse(ContentControl dot)
    {
        var scale = new ScaleTransform();
        dot.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
        dot.RenderTransform = scale;
        var pulse = new DoubleAnimation(1, 1.22, TimeSpan.FromMilliseconds(240))
        {
            AutoReverse = true, FillBehavior = FillBehavior.Stop
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
    }

    private void RemoveDot(ContentControl dot, bool fade)
    {
        if (!fade)
        {
            dot.BeginAnimation(OpacityProperty, null);
            Dots.Children.Remove(dot);
            return;
        }

        // A subsequent turn in this session gets its own element, independent of this fade.
        dot.IsHitTestVisible = false;
        var animation = new DoubleAnimation(dot.Opacity, 0, TimeSpan.FromMilliseconds(300));
        animation.Completed += (_, _) =>
        {
            Dots.Children.Remove(dot);
            if (Dots.Children.Count == 0)
            {
                Visibility = Visibility.Collapsed;
            }
        };
        dot.BeginAnimation(OpacityProperty, animation);
    }

    private bool CanAnimate => IsVisible && SystemParameters.ClientAreaAnimation;

    private void OnAnimationPreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
        {
            RefreshAnimations();
        }
    }

    private void RefreshAnimations()
    {
        foreach (var dot in _dots.Values)
        {
            SetBreathing(dot, Dots.Children.IndexOf(dot));
        }
    }

    private void SetBreathing(ContentControl dot, int index)
    {
        dot.BeginAnimation(OpacityProperty, CanAnimate && dot.Content is CodexTurnStatus.Running
            ? CreateBreathingAnimation(330 * (index + 1), 0.46)
            : null);
    }

    internal static DoubleAnimation CreateBreathingAnimation(long elapsedMs, double minimumOpacity)
    {
        var wave = new DoubleAnimation(1, minimumOpacity, TimeSpan.FromMilliseconds(TaskbarActivityLayout.BreathingPeriodMs / 2))
        {
            BeginTime = TimeSpan.FromMilliseconds(-elapsedMs),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        // Limit the continuous effect only. Transitions and status updates keep their own timing.
        Timeline.SetDesiredFrameRate(wave, TaskbarActivityLayout.BreathingFramesPerSecond);
        return wave;
    }

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }
        if (Dispatcher.CheckAccess())
        {
            RefreshLabels();
        }
        else
        {
            Dispatcher.BeginInvoke(RefreshLabels);
        }
    }

    private void RefreshLabels()
    {
        foreach (var session in _sessions)
        {
            if (_dots.TryGetValue(session.SessionId, out var dot))
            {
                AutomationProperties.SetName(dot, _details.FallbackLabel(session.SessionId));
            }
        }
        AutomationProperties.SetName(OverflowCount, string.Join(Environment.NewLine,
            DetailIds(OverflowCount).Select(_details.FallbackLabel)));
        var summary = Summary(_sessions);
        AutomationProperties.SetName(this, summary);
        AutomationProperties.SetName(AllSessions, Strings.Get("Activity_AllSessions") + " · " + summary);
        if (DetailPopup.IsOpen)
        {
            RefreshDetails();
        }
    }

    internal static string Summary(IEnumerable<CodexSessionActivity> sessions) =>
        string.Join(" · ", sessions.GroupBy(s => s.Status).Select(g => $"{SessionActivityDetails.StateLabel(g.Key)} × {g.Count()}"));

    private bool ShowingList => DetailPopup.IsOpen && DetailPopup.PlacementTarget == AllSessions;

    private void ToggleSessionList(object sender, RoutedEventArgs e)
    {
        if (DismissList()) return;
        _pendingTarget = null;
        _hover.Stop();
        DetailPopup.PlacementTarget = AllSessions;
        RefreshDetails();
    }

    internal bool DismissList()
    {
        if (!ShowingList) return false;
        CloseDetails();
        return true;
    }

    internal void DismissOutsideClick()
    {
        if (!IsMouseOver && !DetailPopup.Child.IsMouseOver) DismissList();
    }

    private void OnListFocusLost(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!DetailPopup.Child.IsMouseOver) DismissList();
    }

    private void OnListKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (!ShowingList) return;
        switch (e.Key)
        {
            case Key.Up: DetailScroll.LineUp(); break;
            case Key.Down: DetailScroll.LineDown(); break;
            case Key.PageUp: DetailScroll.PageUp(); break;
            case Key.PageDown: DetailScroll.PageDown(); break;
            case Key.Home: DetailScroll.ScrollToTop(); break;
            case Key.End: DetailScroll.ScrollToBottom(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void OnDetailEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (ShowingList) return;
        _pendingTarget = (FrameworkElement)sender;
        _hover.Stop();
        _hover.Start();
    }

    private void OnPopupEnter(object sender, System.Windows.Input.MouseEventArgs e) => _hover.Stop();

    private void OnDetailLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (ShowingList) return;
        _pendingTarget = null;
        _hover.Stop();
        _hover.Start();
    }

    private void OnListWheel(object sender, MouseWheelEventArgs e)
    {
        if (ShowingList || DetailPopup.IsOpen && DetailPopup.PlacementTarget == OverflowCount)
        {
            if (e.Delta > 0) DetailScroll.LineUp();
            else DetailScroll.LineDown();
            e.Handled = true;
        }
    }

    private IEnumerable<CodexSessionActivity> DetailSessions(UIElement target) =>
        _sessions.Where(s => target == AllSessions || (_dots.TryGetValue(s.SessionId, out var dot)
            ? target == dot : target == OverflowCount));

    internal string[] DetailIds(UIElement target) =>
        DetailSessions(target).Select(s => s.SessionId).ToArray();

    private void RefreshDetails()
    {
        var targets = DetailSessions(DetailPopup.PlacementTarget)
            .Select(s => new TitleTarget(s.SessionId, s.TurnId, s.SideChat)).ToArray();
        if (targets.Length == 0 || !IsVisible)
        {
            CloseDetails();
            return;
        }
        if (!_requested.SequenceEqual(targets))
        {
            // A hook can precede Bridge's identification of the very same turn.
            _requested = targets;
            _metadataRequest?.Cancel();
            _metadata.Clear();
            DetailScroll.ScrollToTop();
            if (MetadataReader is { } reader)
            {
                _ = LoadMetadataAsync(reader, targets);
            }
        }
        RenderRows();
        DetailPopup.IsOpen = true;
        _age.Start();
    }

    private async Task LoadMetadataAsync(ICodexSessionMetadataReader reader, TitleTarget[] targets)
    {
        // Optional reads can be cancelled without closing the shared activity connection.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _metadataRequest = timeout;
        try
        {
            // Render Bridge labels even while the ordinary Codex lookup is stalled.
            await Task.WhenAll(targets.GroupBy(t => t.SideChat).Select(LoadGroupAsync));
        }
        finally
        {
            if (ReferenceEquals(_metadataRequest, timeout))
            {
                _metadataRequest = null;
            }
        }

        async Task LoadGroupAsync(IGrouping<bool, TitleTarget> group)
        {
            var ids = group.Select(t => t.SessionId).ToArray();
            try
            {
                var result = group.Key
                    ? await reader.ReadSideChatsAsync(ids, timeout.Token)
                    : await reader.ReadAsync(ids, timeout.Token);
                if (timeout.IsCancellationRequested || !ReferenceEquals(_requested, targets)) return;
                foreach (var id in ids)
                {
                    if (result.TryGetValue(id, out var metadata)) _metadata[id] = metadata;
                }
                RenderRows();
            }
            catch (Exception)
            {
                // Keep the stable local labels for the unavailable group.
            }
        }
    }

    private void RenderRows()
    {
        var now = DateTimeOffset.UtcNow;
        var rows = _requested.Select(t =>
            _details.Describe(t.SessionId, _metadata.GetValueOrDefault(t.SessionId), now)).ToArray();
        if (DetailRows.ItemsSource is not SessionDetailRow[] previous || !previous.SequenceEqual(rows))
        {
            DetailRows.ItemsSource = rows;
        }
    }

    private void CloseDetails()
    {
        _hover.Stop();
        _age.Stop();
        _pendingTarget = null;
        _requested = [];
        _metadataRequest?.Cancel();
        _metadata.Clear();
        DetailPopup.IsOpen = false;
        DetailPopup.PlacementTarget = null;
        DetailRows.ItemsSource = null;
    }
}
