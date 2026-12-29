using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using StellaTide.Application;
using StellaTide.Infrastructure.Windows;
using StellaTide.Views;
using StellaTide.Views.Controls;

namespace StellaTide.Tests;

public sealed class TaskbarWindowInteropTests
{
    internal static void VerifyWatcherLifetime(TaskbarLabelWindow label)
    {
        Assert.False(label.IsWatchingWindows);
        label.Opacity = 0;
        label.IsHitTestVisible = false;
        for (int i = 0; i < 2; i++)
        {
            label.ShowLabel();
            Assert.True(label.IsWatchingWindows);
            label.Hide(); // Temporary fullscreen suppression must still observe foreground changes.
            Assert.True(label.IsWatchingWindows);
            label.HideLabel();
            Assert.False(label.IsWatchingWindows);
        }
    }

    // Use the existing STA fixture and real, hidden HWNDs. No Explorer or monitor
    // reconfiguration is needed to reproduce the WPF size write-back.
    internal static void VerifyNativeResizeRecovery(TaskbarLabelWindow label)
    {
        var width = label.Width;
        var height = label.Height;
        // Rounding to the nearest device pixel can shift the WPF value by up to half a DIP.
        const double tolerance = 0.5;
        var anchor = new Window { Width = 900, Height = 48, WindowStyle = WindowStyle.None };
        try
        {
            var target = new WindowInteropHelper(anchor).EnsureHandle();
            var hwnd = new WindowInteropHelper(label).EnsureHandle();
            // 1 DIP can be smaller than the minimum native window on a 96 DPI runner.
            var scale = System.Windows.Media.VisualTreeHelper.GetDpi(label).DpiScaleX;
            foreach (var pixels in new[] { 2, 480 })
            {
                var size = pixels / scale;
                var placement = TaskbarWindowInterop.GetPlacement(hwnd, target, size, size);
                TaskbarWindowInterop.PositionLabel(hwnd, target, placement.Bounds);
                Assert.Equal(pixels, Math.Round(label.Width * scale));
                Assert.Equal(pixels, Math.Round(label.Height * scale));
                for (var tick = 0; tick < 2; tick++)
                {
                    label.Reposition(target);
                    Assert.InRange(label.Width, width - tolerance, width + tolerance);
                    Assert.InRange(label.Height, height - tolerance, height + tolerance);
                    Assert.False(label.IsVisible);
                }
            }
            VerifyVerticalLayout(label, target, scale);
        }
        finally
        {
            anchor.Close();
        }
    }

    private static void VerifyVerticalLayout(TaskbarLabelWindow label, IntPtr target, double scale)
    {
        var surface = Assert.IsType<Border>(label.FindName("LabelSurface"));
        var content = Assert.IsType<StackPanel>(surface.Child);
        var dots = Assert.IsType<ActivityDotsIndicator>(label.FindName("ActivityDots"));
        var value = Assert.IsType<Run>(label.FindName("UsageText"));
        var source = Assert.IsType<Run>(label.FindName("SourceText"));
        var frame = Assert.IsType<Viewbox>(content.Children[1]);
        var dpi = (uint)Math.Round(scale * 96);
        var width = (int)Math.Round(scale * 62);
        var narrow = TaskbarWindowInterop.LabelBounds(102, 40, dpi, new Rectangle(0, 0, width, 1080),
            new Rectangle(0, 800, width, 280));
        label.SetActivityState([]);
        label.UpdateUsage("Weekly limit", 72, null);
        Assert.True(label.ApplyPlacement(target, narrow));
        Assert.Equal(Orientation.Vertical, content.Orientation);
        Assert.Empty(source.Text);
        Assert.Equal("72%", value.Text);
        Assert.Contains("Codex", Assert.IsType<string>(surface.ToolTip));
        Assert.Equal(surface.ToolTip, dots.ToolTip);
        Assert.InRange(label.Width, 49.5, 50.5);
        Assert.InRange(label.Height, 59.5, 60.5);
        CheckStack();
        label.SetActivityState([new("private", "turn", CodexTurnStatus.Running)]);
        var tooltip = Assert.IsType<string>(dots.ToolTip);
        Assert.Contains("Codex", tooltip);
        Assert.Contains("72%", tooltip);
        Assert.Contains("Running × 1", tooltip);
        Assert.DoesNotContain("private", tooltip);
        label.UpdateUsage(null, null, null);
        Assert.Equal("--%", value.Text);
        Assert.Contains("Codex", Assert.IsType<string>(surface.ToolTip));
        Assert.DoesNotContain("72%", Assert.IsType<string>(dots.ToolTip));
        label.ShowSource("Gemini", "—", "Antigravity · Gemini · No data");
        Assert.Equal("—", value.Text);
        Assert.Contains("No data", Assert.IsType<string>(dots.ToolTip));

        const string count = "1234567890 left";
        const string hint = "Antigravity · Gemini · 5h · " + count;
        label.ShowSource("Gemini", count, hint);
        Assert.Empty(source.Text);
        Assert.Equal(count, value.Text);
        Assert.Equal(hint, surface.ToolTip);
        Assert.Contains(hint, Assert.IsType<string>(dots.ToolTip));
        CheckStack();
        label.ShowSource("StellaTide", "", "Choose data sources");
        Assert.Equal("StellaTide", source.Text);
        Assert.Empty(value.Text);
        CheckStack();

        label.ShowSource("AG · Shared", count, hint);
        Assert.True(label.Reposition(target));
        Assert.Equal(Orientation.Horizontal, content.Orientation);
        Assert.Equal("Running × 1", dots.ToolTip);
        label.SetActivityState([]);
        Assert.Null(dots.ToolTip);
        Assert.Equal("AG · Shared", source.Text);
        Assert.Equal(count, value.Text);
        Assert.True(label.Width > 102);
        // A source change can arrive before WPF has remeasured the text's parents.
        label.ShowSource("Gemini", "9%", "Antigravity · Gemini · 9%");
        Assert.True(label.Reposition(target));
        var shortWidth = label.Width;
        label.ShowSource("AG · Shared", count, "Antigravity · Shared · " + count);
        Assert.True(label.Reposition(target));
        Assert.True(label.Width > shortWidth);
        Assert.True(label.ApplyPlacement(target, narrow));
        label.UpdateUsage("Weekly limit", 22, null);
        Assert.Empty(source.Text);
        Assert.True(label.Reposition(target));
        Assert.Equal("Codex", source.Text);
        Assert.Equal("22%", value.Text);
        Assert.InRange(label.Width, 101.5, 102.5);
        Assert.InRange(label.Height, 39.5, 40.5);
        Assert.False(label.IsVisible);

        void CheckStack()
        {
            var size = new System.Windows.Size(label.Width, label.Height);
            surface.Measure(size);
            surface.Arrange(new Rect(size));
            surface.UpdateLayout();
            var icon = dots.TranslatePoint(new System.Windows.Point(8, 8), surface);
            var text = frame.TranslatePoint(new System.Windows.Point(frame.ActualWidth / 2, 0), surface);
            Assert.InRange(icon.X, size.Width / 2 - 1, size.Width / 2 + 1);
            Assert.InRange(text.X, size.Width / 2 - 1, size.Width / 2 + 1);
            Assert.True(icon.Y + 8 < text.Y);
            Assert.InRange(frame.ActualWidth, 1, size.Width);
            Assert.InRange(text.Y + frame.ActualHeight, 1, size.Height);
        }
    }

    [Theory]
    [InlineData(96, 102, 40)]
    [InlineData(120, 128, 50)]
    [InlineData(144, 153, 60)]
    [InlineData(192, 204, 80)]
    public void LabelIsCenteredImmediatelyBeforeTheTrayAtTheWindowScale(int dpi, int width, int height)
    {
        var placement = TaskbarWindowInterop.LabelBounds(102, 40, (uint)dpi,
            new Rectangle(0, 1104, 1920, 96), new Rectangle(1700, 1104, 220, 96));
        Assert.False(placement.Stacked);
        Assert.Equal(new Rectangle(1700 - width, 1152 - height / 2, width, height), placement.Bounds);
    }

    [Fact]
    public void MovingTheTaskbarPreservesNegativeOriginsAndAutoHideOffsets()
    {
        var top = TaskbarWindowInterop.LabelBounds(102, 40, 144,
            new Rectangle(-1920, -900, 1920, 72), new Rectangle(-320, -900, 320, 72));
        Assert.Equal(new Rectangle(-473, -894, 153, 60), top.Bounds);
        var hidden = TaskbarWindowInterop.LabelBounds(102, 40, 192,
            new Rectangle(0, 1998, 2940, 96), null);
        Assert.Equal(new Rectangle(2496, 2006, 204, 80), hidden.Bounds);
    }

    [Theory]
    [InlineData(96, 0, 0, 62, 6, 50, 60)]
    [InlineData(96, 1858, 0, 62, 1864, 50, 60)]
    [InlineData(96, 0, 0, 40, 2, 36, 60)]
    [InlineData(120, 0, 0, 78, 8, 62, 75)]
    [InlineData(144, -1920, -900, 93, -1911, 75, 90)]
    [InlineData(192, 3716, 0, 124, 3728, 100, 120)]
    public void NarrowVerticalBarsCenterStackedContentAboveTheTray(
        int dpi, int left, int top, int barWidth, int x, int width, int height)
    {
        var bar = new Rectangle(left, top, barWidth, 1080);
        var tray = new Rectangle(left, top + 900, barWidth, 180);
        var placement = TaskbarWindowInterop.LabelBounds(102, 40, (uint)dpi, bar, tray);
        Assert.True(placement.Stacked);
        Assert.Equal(new Rectangle(x, tray.Top - height, width, height), placement.Bounds);
        Assert.True(bar.Contains(placement.Bounds));
    }

    [Fact]
    public void WideVerticalBarUsesTheMeasuredSourceWidth()
    {
        var bar = new Rectangle(0, 0, 132, 1080);
        var tray = new Rectangle(0, 800, 132, 280);
        var codex = TaskbarWindowInterop.LabelBounds(102, 40, 96, bar, tray);
        Assert.False(codex.Stacked);
        Assert.Equal(new Rectangle(15, 760, 102, 40), codex.Bounds);
        var longer = TaskbarWindowInterop.LabelBounds(164, 40, 96, bar, tray);
        Assert.True(longer.Stacked);
        Assert.Equal(new Rectangle(41, 740, 50, 60), longer.Bounds);
    }

    [Fact]
    public void VerticalBarsNeverFollowTheHiddenTrayOntoAnAdjacentMonitorOrGuessItsLocation()
    {
        var screen = new Rectangle(0, 0, 1920, 1080);
        foreach (var left in new[] { -60, 1918 })
        {
            var hidden = new Rectangle(left, 0, 62, 1080);
            var tray = new Rectangle(left, 800, 62, 280);
            Assert.True(TaskbarWindowInterop.LabelBounds(102, 40, 96, hidden, tray, screen).Bounds.IsEmpty);
        }
        var bar = new Rectangle(0, 0, 62, 1080);
        Assert.True(TaskbarWindowInterop.LabelBounds(102, 40, 96, bar, null, screen).Bounds.IsEmpty);
        Assert.True(TaskbarWindowInterop.LabelBounds(102, 40, 96, bar, new Rectangle(0, 28, 62, 1052), screen).Bounds.IsEmpty);
        Assert.False(TaskbarWindowInterop.LabelBounds(102, 40, 96, bar, new Rectangle(0, 800, 62, 280), screen).Bounds.IsEmpty);
    }
}
