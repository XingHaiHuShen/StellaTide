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
        var size = new Size(window.Width, window.Height);
        window.UpdateUsage("Weekly limit", 100, null);
        surface.Measure(size);
        surface.Arrange(new Rect(size));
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
        sessions[8] = sessions[8] with { Status = CodexTurnStatus.WaitingForApproval };
        foreach (var n in new[] { 9, 20, 21, 22, 23, 24, 25, 26, 27, 100, 25, 9 })
        {
            window.SetActivityState(sessions[..n]);
            surface.Measure(size);
            surface.Arrange(new Rect(size));
            Assert.DoesNotContain("private", AutomationProperties.GetName(indicator), StringComparison.Ordinal);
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
            Assert.Same(window.FindResource("ActivityCompletedBrush"), ((DotPath)dots.Children[1]).Fill);
            Assert.Same(window.FindResource("ActivityFailedBrush"), ((DotPath)dots.Children[2]).Fill);
            Assert.Same(window.FindResource("ActivityUncertainBrush"), ((DotPath)dots.Children[3]).Fill);
            Assert.Same(window.FindResource("TaskbarTextPrimaryBrush"), ((DotPath)dots.Children[4]).Fill);
        }
        window.SetSystemTheme(EffectiveTheme.Dark);
        Assert.Equal(Color.FromRgb(242, 242, 242),
            Assert.IsType<SolidColorBrush>(((DotPath)dots.Children[4]).Fill).Color);
        var original = Strings.Current.Culture;
        try
        {
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo("zh-CN"));
            Assert.Contains("等待授权 × 1", Assert.IsType<string>(indicator.ToolTip), StringComparison.Ordinal);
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
