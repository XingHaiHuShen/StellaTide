namespace StellaTide.Views;

internal static class WidgetPageLayout
{
    internal const double CompactMaximumHeight = 292d;
    private const double SettingsHeight = 580d;

    internal static double DetailedHeight(double workAreaHeight) =>
        Math.Clamp(workAreaHeight - 40d, CompactMaximumHeight, 620d);

    internal static double RequestedHeight(double workAreaHeight, double compactHeight, bool detailed, bool settings)
    {
        var overview = detailed ? DetailedHeight(workAreaHeight) : compactHeight;
        return settings ? Math.Max(SettingsHeight, overview) : overview;
    }

    // Use the fitted height for both Height and MinHeight. A short work area
    // can be smaller than even the compact page after a scale change.
    internal static (double Top, double Height) Fit(
        (double Top, double Bottom) workArea, double bottom, double requestedHeight)
    {
        var available = workArea.Bottom - workArea.Top;
        if (available <= 0) return (bottom - requestedHeight, requestedHeight);
        if (requestedHeight >= available) return (workArea.Top, available);

        var top = Math.Clamp(bottom - requestedHeight, workArea.Top, workArea.Bottom - requestedHeight);
        return (top, requestedHeight);
    }
}
