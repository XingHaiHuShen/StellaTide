using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using StellaTide.Application;
using StellaTide.Localization;
using StellaTide.Views.Controls;

namespace StellaTide.Tests;

internal static class SessionActivityIndicatorChecks
{
    public static void Verify()
    {
        foreach (var (phase, minimum) in new[] { (330, 0.46), (2450, 0.5) })
        {
            var wave = SessionActivityIndicator.CreateBreathingAnimation(phase, minimum);
            Assert.Equal(24, Timeline.GetDesiredFrameRate(wave));
            Assert.Equal(TimeSpan.FromMilliseconds(-phase), wave.BeginTime);
            Assert.Equal(TimeSpan.FromMilliseconds(1050), wave.Duration.TimeSpan);
            Assert.Equal(1d, wave.From);
            Assert.Equal(minimum, wave.To);
            Assert.True(wave.AutoReverse);
            Assert.Equal(RepeatBehavior.Forever, wave.RepeatBehavior);
        }

        var indicator = new SessionActivityIndicator();
        var list = Assert.IsType<Button>(indicator.FindName("AllSessions"));
        Assert.True(list.Focusable);
        var dots = Assert.IsType<StackPanel>(indicator.FindName("Dots"));
        var overflow = Assert.IsType<TextBlock>(indicator.FindName("OverflowCount"));
        Assert.Equal(Visibility.Collapsed, indicator.Visibility);

        var sessions = Enumerable.Range(1, 10)
            .Select(i => new CodexSessionActivity($"private-{i}", $"turn-{i}", CodexTurnStatus.Running))
            .ToArray();
        sessions[4] = sessions[4] with { Status = CodexTurnStatus.WaitingForApproval };
        sessions[5] = sessions[5] with { Status = CodexTurnStatus.Unknown };
        sessions[6] = sessions[6] with { Status = CodexTurnStatus.Completed };
        sessions[7] = sessions[7] with { Status = CodexTurnStatus.Failed };
        sessions[8] = sessions[8] with { Status = CodexTurnStatus.WaitingForAnswer };
        sessions[9] = sessions[9] with { Status = CodexTurnStatus.WaitingForAnswer };
        indicator.Update(sessions);
        indicator.Measure(new Size(140, 20));
        indicator.Arrange(new Rect(indicator.DesiredSize));
        Assert.Equal(Visibility.Visible, indicator.Visibility);
        Assert.True(indicator.DesiredSize.Width < 120);
        Assert.Equal(6, dots.Children.Count);
        Assert.Equal("+4", overflow.Text);
        Assert.Equal(sessions.Select(session => session.SessionId), indicator.DetailIds(list));
        Assert.DoesNotContain("private-", AutomationProperties.GetName(list), StringComparison.Ordinal);
        Assert.Contains("Waiting for an answer × 2", AutomationProperties.GetName(list), StringComparison.Ordinal);
        Assert.Equal(["private-2", "private-3", "private-4", "private-10"], indicator.DetailIds(overflow));
        Assert.Equal(4, AutomationProperties.GetName(overflow).Split(Environment.NewLine).Length);
        Assert.Contains("Waiting for an answer × 2", AutomationProperties.GetName(indicator), StringComparison.Ordinal);
        Assert.DoesNotContain("private-", AutomationProperties.GetName(indicator), StringComparison.Ordinal);

        var running = Assert.IsType<ContentControl>(dots.Children[0]);
        var failed = Assert.IsType<ContentControl>(dots.Children[4]);
        Assert.Equal("Session 08 | Codex | Failed", AutomationProperties.GetName(failed));
        Assert.Equal("private-8", Assert.Single(indicator.DetailIds(failed)));
        Assert.Same(indicator.FindResource("ActivityRunningBrush"), Face(running).Fill);
        var waiting = Assert.IsType<ContentControl>(dots.Children[1]);
        Assert.Same(indicator.FindResource("ActivityApprovalBrush"), Face(waiting).Fill);
        Assert.Equal("Session 05 | Codex | Waiting for approval", AutomationProperties.GetName(waiting));
        var uncertain = Face(dots.Children[2]);
        Assert.Same(indicator.FindResource("ActivityUncertainBrush"), uncertain.Fill);
        Assert.Null(uncertain.Stroke);
        Assert.Same(indicator.FindResource("ActivityCompletedBrush"), Face(dots.Children[3]).Fill);
        Assert.Same(indicator.FindResource("ActivityFailedBrush"), Face(failed).Fill);
        var question = Assert.IsType<ContentControl>(dots.Children[5]);
        Assert.Equal("Session 09 | Codex | Waiting for an answer", AutomationProperties.GetName(question));
        Assert.Same(indicator.FindResource("ActivityAnswerBrush"), Face(question).Fill);
        Assert.Null(Face(question).Stroke);
        Assert.False(question.HasAnimatedProperties);
        Assert.False(running.HasAnimatedProperties);

        var original = Strings.Current.Culture;
        try
        {
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo("zh-CN"));
            Assert.Equal("会话 08 | Codex | 本轮报错", AutomationProperties.GetName(failed));
            Assert.Equal("会话 05 | Codex | 等待授权", AutomationProperties.GetName(waiting));
            Assert.Equal("会话 09 | Codex | 等待回答", AutomationProperties.GetName(question));
            Assert.Contains("会话 10 | Codex | 等待回答", AutomationProperties.GetName(overflow), StringComparison.Ordinal);
            indicator.Update([sessions[7], sessions[8] with { Status = CodexTurnStatus.Running }]);
            indicator.Measure(new Size(140, 20));
            indicator.Arrange(new Rect(indicator.DesiredSize));
            Assert.Same(question, dots.Children[1]);
            Assert.Equal("会话 09 | Codex | 运行中", AutomationProperties.GetName(question));
            Assert.Same(indicator.FindResource("ActivityRunningBrush"), Face(question).Fill);
            indicator.Update([sessions[7] with { TurnId = "next", Status = CodexTurnStatus.Running }]);
            Assert.Same(failed, Assert.Single(dots.Children.Cast<ContentControl>()));
            Assert.Equal("会话 08 | Codex | 运行中", AutomationProperties.GetName(failed));
            Assert.Empty(indicator.DetailIds(overflow));
            Assert.Equal("private-8", Assert.Single(indicator.DetailIds(list)));
            Assert.Equal(Visibility.Collapsed, overflow.Visibility);
            indicator.Update([sessions[7] with { Status = CodexTurnStatus.Interrupted }]);
            Assert.Empty(dots.Children);
            Assert.Empty(indicator.DetailIds(list));
            Assert.Equal(Visibility.Collapsed, indicator.Visibility);
        }
        finally
        {
            Strings.Current.SetCulture(original);
        }
    }

    private static Ellipse Face(DependencyObject control)
    {
        while (control is not Grid)
        {
            control = VisualTreeHelper.GetChild(control, 0);
        }
        return Assert.IsType<Ellipse>(((Grid)control).Children[1]);
    }
}
