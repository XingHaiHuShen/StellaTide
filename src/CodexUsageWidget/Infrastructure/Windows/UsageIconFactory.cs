using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using CodexUsageWidget.Infrastructure.Settings;

namespace CodexUsageWidget.Infrastructure.Windows;

internal static class UsageIconFactory
{
    public static System.Drawing.Icon Create(double? remainingPercent, EffectiveTheme systemTheme, int size)
    {
        var resource = systemTheme == EffectiveTheme.Light
            ? "StellaTide.Tray.OnLight.ico"
            : "StellaTide.Tray.OnDark.ico";
        using var stream = typeof(UsageIconFactory).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing tray icon resource: {resource}");
        using var icon = new System.Drawing.Icon(stream, size, size);
        using var bitmap = icon.ToBitmap();
        using var graphics = System.Drawing.Graphics.FromImage(bitmap);
        graphics.CompositingQuality = CompositingQuality.HighQuality;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.SmoothingMode = SmoothingMode.HighQuality;
        graphics.ScaleTransform(bitmap.Width / 64f, bitmap.Height / 64f);

        var indicatorColor = remainingPercent switch
        {
            null => System.Drawing.Color.FromArgb(151, 163, 182),
            <= 10 => System.Drawing.Color.FromArgb(240, 112, 112),
            <= 25 => System.Drawing.Color.FromArgb(240, 179, 94),
            _ => System.Drawing.Color.FromArgb(101, 216, 146)
        };

        // Leave a transparent gap so the dot stays separate from the tide on either taskbar.
        graphics.CompositingMode = CompositingMode.SourceCopy;
        graphics.FillEllipse(System.Drawing.Brushes.Transparent, 39, 39, 26, 26);
        graphics.CompositingMode = CompositingMode.SourceOver;
        using var indicatorBrush = new System.Drawing.SolidBrush(indicatorColor);
        graphics.FillEllipse(indicatorBrush, 43, 43, 18, 18);
        return CloneIcon(bitmap);
    }

    private static System.Drawing.Icon CloneIcon(System.Drawing.Bitmap bitmap)
    {
        var iconHandle = bitmap.GetHicon();
        try
        {
            using var temporaryIcon = System.Drawing.Icon.FromHandle(iconHandle);
            return (System.Drawing.Icon)temporaryIcon.Clone();
        }
        finally
        {
            DestroyIcon(iconHandle);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr iconHandle);
}
