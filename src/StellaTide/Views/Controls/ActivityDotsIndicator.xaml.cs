using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using StellaTide.Application;
using Dot = StellaTide.Views.Controls.TaskbarActivityLayout.Dot;
using Path = System.Windows.Shapes.Path;

namespace StellaTide.Views.Controls;

public partial class ActivityDotsIndicator : System.Windows.Controls.UserControl
{
    private const int PeriodMs = 2100;
    private static readonly Duration MoveDuration = new(TimeSpan.FromMilliseconds(260));
    private CodexSessionActivity[] _sessions = [];
    private CodexTurnStatus[] _states = [];
    private Dot[] _layout = [];

    public ActivityDotsIndicator()
    {
        InitializeComponent();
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
            RefreshBreathing();
        };
        Update([]);
    }

    private bool CanAnimate => IsVisible && SystemParameters.ClientAreaAnimation;

    internal void Update(IReadOnlyList<CodexSessionActivity> sessions)
    {
        var previousCount = _sessions.Length;
        _sessions = SessionActivityIndicator.DisplaySessions(sessions);
        _states = TaskbarActivityLayout.Order(_sessions);
        RefreshLabels();
        if (_states.Length > TaskbarActivityLayout.MaximumDots)
        {
            if (_layout.Length > 0)
            {
                ClearDots();
                _layout = [];
            }
            NumberHost.Visibility = Visibility.Visible;
            CountLabel.Text = _states.Length.ToString(CultureInfo.CurrentCulture);
            CountLabel.SetResourceReference(TextBlock.ForegroundProperty, BrushKey(_states[0]));
        }
        else
        {
            NumberHost.Visibility = Visibility.Collapsed;
            CountLabel.Text = string.Empty;
            if (_layout.Length == 0 || _states.Length != previousCount)
            {
                ArrangeDots(TaskbarActivityLayout.Create(_states.Length));
            }
            for (var i = 0; i < _layout.Length; i++)
            {
                var path = (Path)DotHost.Children[i];
                path.SetResourceReference(Path.FillProperty,
                    _states.Length == 0 ? "TaskbarActivityIdleBrush" : BrushKey(_states[i]));
                path.Opacity = _states.Length == 0 ? 0.7 : 1;
            }
        }
        RefreshBreathing();
    }

    internal void RefreshLabels()
    {
        var summary = SessionActivityIndicator.Summary(_sessions);
        ToolTip = _sessions.Length == 0 ? null : summary;
        AutomationProperties.SetName(this, summary);
    }

    private static string BrushKey(CodexTurnStatus status) => status switch
    {
        CodexTurnStatus.Running => "TaskbarTextPrimaryBrush",
        CodexTurnStatus.WaitingForApproval => "ActivityApprovalBrush",
        CodexTurnStatus.WaitingForAnswer => "ActivityAnswerBrush",
        CodexTurnStatus.Completed => "ActivityCompletedBrush",
        CodexTurnStatus.Failed => "ActivityFailedBrush",
        _ => "ActivityUncertainBrush"
    };

    private void ClearDots()
    {
        foreach (Path dot in DotHost.Children)
        {
            dot.BeginAnimation(OpacityProperty, null);
        }
        DotHost.Children.Clear();
    }

    private void ArrangeDots(Dot[] layout)
    {
        var animate = CanAnimate && _layout.Length != 0 && _states.Length != 0;
        var matches = animate ? TaskbarActivityLayout.Match(_layout, layout) : [];
        var paths = new Path[layout.Length];
        for (var i = 0; i < layout.Length; i++)
        {
            var target = layout[i];
            var radius = target.Diameter / 2;
            var geometry = new EllipseGeometry(target.Position, radius, radius);
            if (animate)
            {
                // Read the current geometry so rapid changes can interrupt a move smoothly.
                var prior = matches[i] >= 0
                    ? (EllipseGeometry)((Path)DotHost.Children[matches[i]]).Data
                    : null;
                if (prior is not null && prior.Center != target.Position)
                {
                    geometry.BeginAnimation(EllipseGeometry.CenterProperty,
                        new PointAnimation(prior.Center, target.Position, MoveDuration)
                        {
                            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                            FillBehavior = FillBehavior.Stop
                        });
                }
                if (prior?.RadiusX != radius)
                {
                    var size = new DoubleAnimation(prior?.RadiusX ?? 0, radius, MoveDuration)
                    {
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                        FillBehavior = FillBehavior.Stop
                    };
                    geometry.BeginAnimation(EllipseGeometry.RadiusXProperty, size);
                    geometry.BeginAnimation(EllipseGeometry.RadiusYProperty, size);
                }
            }
            paths[i] = new Path { Data = geometry, Stretch = Stretch.None };
        }
        ClearDots();
        foreach (var path in paths)
        {
            DotHost.Children.Add(path);
        }
        _layout = layout;
    }

    private void OnAnimationPreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
        {
            RefreshBreathing();
        }
    }

    private void RefreshBreathing()
    {
        var animate = CanAnimate;
        var numeric = _states.Length > TaskbarActivityLayout.MaximumDots;
        var running = _states.Count(state => state == CodexTurnStatus.Running);
        var phase = Environment.TickCount64 % PeriodMs;
        var index = 0;
        CountLabel.BeginAnimation(OpacityProperty, animate && numeric && running == _states.Length
            ? Wave(phase) : null);
        for (var i = 0; i < DotHost.Children.Count; i++)
        {
            var breathe = animate && running > 0 && _states[i] == CodexTurnStatus.Running;
            DotHost.Children[i].BeginAnimation(OpacityProperty, breathe
                ? Wave(phase + PeriodMs - PeriodMs * index++ / running) : null);
        }
    }

    private static DoubleAnimation Wave(long elapsedMs) =>
        new(1, 0.5, TimeSpan.FromMilliseconds(PeriodMs / 2))
        {
            BeginTime = TimeSpan.FromMilliseconds(-elapsedMs),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
}
