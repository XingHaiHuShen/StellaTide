using System.IO;

namespace StellaTide.Infrastructure;

public static class AppPaths
{
    private const string PendingResetFileName = "pending-rate-limit-reset.json";

    private static string LocalAppData =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string LocalDataDirectory => Path.Combine(LocalAppData, "StellaTide");

    internal static string LegacyDataDirectory => Path.Combine(LocalAppData, "CodexUsageWidget");

    public static string DisplayModeFile => Path.Combine(LocalDataDirectory, "display-mode.txt");

    public static string WidgetDensityFile => Path.Combine(LocalDataDirectory, "widget-density.txt");

    public static string ScrollBarPreferenceFile => Path.Combine(LocalDataDirectory, "scroll-bars.txt");

    public static string DetailedViewSectionsFile => Path.Combine(LocalDataDirectory, "detail-modules.txt");

    public static string DisplayedLimitPreferenceFile => Path.Combine(
        LocalDataDirectory,
        "displayed-limit.txt");

    public static string ThemePreferenceFile => Path.Combine(LocalDataDirectory, "theme.txt");

    public static string LanguagePreferenceFile => Path.Combine(LocalDataDirectory, "language.txt");

    public static string TimeFormatPreferenceFile => Path.Combine(
        LocalDataDirectory,
        "time-format.txt");

    public static string AccentPaletteFile => Path.Combine(LocalDataDirectory, "accent-palette.txt");

    public static string PendingRateLimitResetAttemptFile => Path.Combine(LocalDataDirectory, PendingResetFileName);

    internal static string LegacyPendingResetFile => Path.Combine(LegacyDataDirectory, PendingResetFileName);

    public static string LogDirectory => Path.Combine(LocalDataDirectory, "logs");
}
