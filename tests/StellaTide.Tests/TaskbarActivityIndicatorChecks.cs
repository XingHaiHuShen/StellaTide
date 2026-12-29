using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using StellaTide.Application;
using StellaTide.Infrastructure.Settings;
using StellaTide.Localization;
using StellaTide.Views;
using StellaTide.Views.Controls;
using DotPath = System.Windows.Shapes.Path;

namespace StellaTide.Tests;

internal static class TaskbarActivityIndicatorChecks
{
    public static void Verify(TaskbarLabelWindow window)
    {
        var indicator = Assert.IsType<ActivityDotsIndicator>(window.FindName("ActivityDots"));
        var dots = Assert.IsType<Grid>(indicator.FindName("DotHost"));
        var number = Assert.IsType<TextBlock>(indicator.FindName("CountLabel"));
        var surface = Assert.IsType<Border>(window.FindName("LabelSurface"));
        var content = Assert.IsType<StackPanel>(surface.Child);
        Assert.Equal(Orientation.Horizontal, content.Orientation);
        Assert.Same(window.FindName("TaskbarMenu"), surface.ContextMenu);
        Assert.False(window.ShowActivated);
        Assert.False(window.Focusable);
        var size = new Size(window.Width, window.Height);
        foreach (var percent in new double?[] { null, 0, 79, 100 })
        {
            window.UpdateUsage("Weekly limit", percent, null);
            surface.Measure(size);
            surface.Arrange(new Rect(size));
            // Center the indicator and text together within the full hover background.
            var center = content.TranslatePoint(new Point(content.ActualWidth / 2, content.ActualHeight / 2), surface);
            Assert.InRange(center.X, surface.ActualWidth / 2 - 0.5, surface.ActualWidth / 2 + 0.5);
            Assert.InRange(center.Y, surface.ActualHeight / 2 - 0.5, surface.ActualHeight / 2 + 0.5);
        }
        Assert.Equal(16, indicator.ActualWidth);
        Assert.Equal(16, indicator.ActualHeight);
        Assert.Null(indicator.ToolTip);
        Assert.Single(dots.Children.Cast<DotPath>());
        Assert.Equal(0.7, dots.Children[0].Opacity);

        var sessions = Enumerable.Range(1, 100)
            .Select(i => new CodexSessionActivity($"private-{i}", $"turn-{i}", CodexTurnStatus.Running))
            .ToArray();
        window.SetActivityState([sessions[0], sessions[0], sessions[1] with { Status = CodexTurnStatus.Interrupted }]);
        var single = Assert.Single(dots.Children.Cast<DotPath>());
        Assert.Equal(Color.FromRgb(32, 33, 36), Assert.IsType<SolidColorBrush>(single.Fill).Color);
        Assert.Equal("Running × 1", indicator.ToolTip);
        Assert.False(single.HasAnimatedProperties);

        sessions[1] = sessions[1] with { Status = CodexTurnStatus.Completed };
        sessions[2] = sessions[2] with { Status = CodexTurnStatus.Failed };
        sessions[3] = sessions[3] with { Status = CodexTurnStatus.Unknown };
        sessions[7] = sessions[7] with { Status = CodexTurnStatus.WaitingForAnswer };
        sessions[8] = sessions[8] with { Status = CodexTurnStatus.WaitingForApproval };
        foreach (var n in new[] { 9, 20, 21, 22, 23, 24, 25, 26, 27, 100, 25, 9 })
        {
            window.SetActivityState(sessions[..n]);
            surface.Measure(size);
            surface.Arrange(new Rect(size));
            Assert.DoesNotContain("private", AutomationProperties.GetName(indicator), StringComparison.Ordinal);
            Assert.Contains("Waiting for an answer × 1", Assert.IsType<string>(indicator.ToolTip), StringComparison.Ordinal);
            if (n > 25)
            {
                Assert.Empty(dots.Children);
                Assert.Equal(n.ToString(CultureInfo.InvariantCulture), number.Text);
                Assert.Same(window.FindResource("ActivityApprovalBrush"), number.Foreground);
                continue;
            }
            Assert.Equal(n, dots.Children.Count);
            Assert.Empty(number.Text);
            var first = Assert.IsType<DotPath>(dots.Children[0]);
            Assert.Equal(new Point(8, 8), Assert.IsType<EllipseGeometry>(first.Data).Center);
            Assert.Same(window.FindResource("ActivityApprovalBrush"), first.Fill);
            var question = Assert.IsType<DotPath>(dots.Children[1]);
            Assert.Same(window.FindResource("ActivityAnswerBrush"), question.Fill);
            Assert.Null(question.Stroke);
            Assert.False(question.HasAnimatedProperties);
            Assert.Same(window.FindResource("ActivityCompletedBrush"), ((DotPath)dots.Children[2]).Fill);
            Assert.Same(window.FindResource("ActivityFailedBrush"), ((DotPath)dots.Children[3]).Fill);
            Assert.Same(window.FindResource("ActivityUncertainBrush"), ((DotPath)dots.Children[4]).Fill);
            Assert.Same(window.FindResource("TaskbarTextPrimaryBrush"), ((DotPath)dots.Children[5]).Fill);
        }
        var lightAnswerColor = Assert.IsType<SolidColorBrush>(((DotPath)dots.Children[1]).Fill).Color;
        window.SetSystemTheme(EffectiveTheme.Dark);
        Assert.Same(window.FindResource("ActivityAnswerBrush"), ((DotPath)dots.Children[1]).Fill);
        Assert.NotEqual(lightAnswerColor, Assert.IsType<SolidColorBrush>(((DotPath)dots.Children[1]).Fill).Color);
        Assert.Equal(Color.FromRgb(242, 242, 242),
            Assert.IsType<SolidColorBrush>(((DotPath)dots.Children[5]).Fill).Color);
        var original = Strings.Current.Culture;
        try
        {
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo("zh-CN"));
            Assert.Contains("等待授权 × 1", Assert.IsType<string>(indicator.ToolTip), StringComparison.Ordinal);
            Assert.Contains("等待回答 × 1", AutomationProperties.GetName(indicator), StringComparison.Ordinal);
            sessions[8] = sessions[8] with { Status = CodexTurnStatus.WaitingForAnswer };
            window.SetActivityState(sessions[..26]);
            Assert.Equal("26", number.Text);
            Assert.Same(window.FindResource("ActivityAnswerBrush"), number.Foreground);
            Assert.Contains("等待回答 × 2", Assert.IsType<string>(indicator.ToolTip), StringComparison.Ordinal);
            window.SetActivityState([sessions[7] with { Status = CodexTurnStatus.Running }]);
            Assert.Equal("运行中 × 1", indicator.ToolTip);
            Assert.Same(window.FindResource("TaskbarTextPrimaryBrush"), Assert.Single(dots.Children.Cast<DotPath>()).Fill);
        }
        finally
        {
            Strings.Current.SetCulture(original);
        }
        window.SetSystemTheme(EffectiveTheme.Light);
        window.SetActivityState([]);
        Assert.Null(indicator.ToolTip);
        Assert.Equal(0.7, Assert.Single(dots.Children.Cast<DotPath>()).Opacity);
    }
}
