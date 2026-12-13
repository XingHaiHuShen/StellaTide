using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using StellaTide.Application;
using StellaTide.Localization;

namespace StellaTide.Views.Controls;

public partial class SessionActivityIndicator : System.Windows.Controls.UserControl
{
    private const int MaximumDots = 6;
    private readonly Dictionary<string, ContentControl> _dots = new(StringComparer.Ordinal);
    private CodexSessionActivity[] _sessions = [];

    public SessionActivityIndicator()
    {
        InitializeComponent();
        PropertyChangedEventManager.AddHandler(Strings.Current, OnLanguageChanged, "Item[]");
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                SystemParameters.StaticPropertyChanged += OnAnimationPreferenceChanged;
            }
            else
            {
                SystemParameters.StaticPropertyChanged -= OnAnimationPreferenceChanged;
            }
            RefreshAnimations();
        };
    }

    internal static CodexSessionActivity[] DisplaySessions(IReadOnlyList<CodexSessionActivity> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        return sessions.Where(s => s.Status != CodexTurnStatus.Interrupted)
            .DistinctBy(s => s.SessionId, StringComparer.Ordinal).ToArray();
    }

    public void Update(IReadOnlyList<CodexSessionActivity> sessions)
    {
        _sessions = DisplaySessions(sessions);
        // Keep each reported state represented, even if an error occurs beyond the first six.
        var visible = _sessions.DistinctBy(s => s.Status).Concat(_sessions)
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
                Dots.Children.Insert(index, dot);
                _dots.Add(session.SessionId, dot);
            }
            else if (!fade && Dots.Children[index] != dot)
            {
                Dots.Children.Remove(dot);
                Dots.Children.Insert(index, dot);
            }
            if (!Equals(dot.Content, session.Status))
            {
                dot.Content = session.Status;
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
            ? new DoubleAnimation(1, 0.46, TimeSpan.FromSeconds(1.05))
            {
                BeginTime = TimeSpan.FromMilliseconds(-330 * (index + 1)),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            }
            : null);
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
        for (var i = 0; i < _sessions.Length; i++)
        {
            var session = _sessions[i];
            if (_dots.TryGetValue(session.SessionId, out var dot))
            {
                var label = Strings.Format("Activity_SessionStatus", i + 1, StateLabel(session.Status));
                dot.ToolTip = label;
                AutomationProperties.SetName(dot, label);
            }
        }
        var overflow = Summary(_sessions.Where(s => !_dots.ContainsKey(s.SessionId)));
        OverflowCount.ToolTip = overflow;
        AutomationProperties.SetName(OverflowCount, overflow);
        AutomationProperties.SetName(this, Summary(_sessions));
    }

    internal static string Summary(IEnumerable<CodexSessionActivity> sessions) =>
        string.Join(" · ", sessions.GroupBy(s => s.Status).Select(g => $"{StateLabel(g.Key)} × {g.Count()}"));

    private static string StateLabel(CodexTurnStatus status) => Strings.Get(status switch
    {
        CodexTurnStatus.Running => "Activity_Running",
        CodexTurnStatus.WaitingForApproval => "Activity_WaitingForApproval",
        CodexTurnStatus.WaitingForAnswer => "Activity_WaitingForAnswer",
        CodexTurnStatus.Completed => "Activity_Completed",
        CodexTurnStatus.Failed => "Activity_Failed",
        _ => "Activity_Unconfirmed"
    });
}
