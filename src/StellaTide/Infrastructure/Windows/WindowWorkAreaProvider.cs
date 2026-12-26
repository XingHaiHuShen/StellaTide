using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace StellaTide.Infrastructure.Windows;

public static class WindowWorkAreaProvider
{
    public static (double Top, double Bottom) GetVerticalBoundsInDips(Window referenceWindow)
    {
        var handle = new WindowInteropHelper(referenceWindow).Handle;
        var workArea = Forms.Screen.FromHandle(handle).WorkingArea;
        var origin = referenceWindow.PointToScreen(new System.Windows.Point(0, 0));
        var dpiScale = VisualTreeHelper.GetDpi(referenceWindow).DpiScaleY;
        return GetVerticalBoundsInDips(workArea, referenceWindow.Top, origin.Y, dpiScale);
    }

    // Convert offsets from the same window. Different monitors need not share
    // an origin in WPF coordinates and screen pixels.
    internal static (double Top, double Bottom) GetVerticalBoundsInDips(
        System.Drawing.Rectangle workArea, double windowTop, double originY, double dpiScale) =>
        (windowTop + (workArea.Top - originY) / dpiScale,
         windowTop + (workArea.Bottom - originY) / dpiScale);
}
