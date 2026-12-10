using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace CodexUsageWidget.Infrastructure.Windows;

public static class WindowWorkAreaProvider
{
    public static (double Top, double Bottom) GetVerticalBoundsInDips(Window referenceWindow)
    {
        var handle = new WindowInteropHelper(referenceWindow).Handle;
        var workArea = Forms.Screen.FromHandle(handle).WorkingArea;
        var origin = referenceWindow.PointToScreen(new System.Windows.Point(0, 0));
        var dpiScale = VisualTreeHelper.GetDpi(referenceWindow).DpiScaleY;
        return (
            referenceWindow.Top + (workArea.Top - origin.Y) / dpiScale,
            referenceWindow.Top + (workArea.Bottom - origin.Y) / dpiScale);
    }
}
