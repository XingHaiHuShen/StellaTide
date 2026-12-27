using System.Drawing;
using System.Windows;
using System.Windows.Interop;
using StellaTide.Infrastructure.Windows;
using StellaTide.Views;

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
                TaskbarWindowInterop.PositionNextToNotificationArea(hwnd, target, size, size);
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
        }
        finally
        {
            anchor.Close();
        }
    }

    [Theory]
    [InlineData(96, 102, 40)]
    [InlineData(120, 128, 50)]
    [InlineData(144, 153, 60)]
    [InlineData(192, 204, 80)]
    public void LabelIsCenteredImmediatelyBeforeTheTrayAtTheWindowScale(int dpi, int width, int height)
    {
        var bounds = TaskbarWindowInterop.LabelBounds(102, 40, (uint)dpi, 1700, 1104, 1200);
        Assert.Equal(new Rectangle(1700 - width, 1152 - height / 2, width, height), bounds);
    }

    [Fact]
    public void MovingTheTaskbarPreservesNegativeOriginsAndAutoHideOffsets()
    {
        var top = TaskbarWindowInterop.LabelBounds(102, 40, 144, -320, -900, -828);
        Assert.Equal(new Rectangle(-473, -894, 153, 60), top);
        var hidden = TaskbarWindowInterop.LabelBounds(102, 40, 192, 2700, 1998, 2094);
        Assert.Equal(new Rectangle(2496, 2006, 204, 80), hidden);
    }
}
