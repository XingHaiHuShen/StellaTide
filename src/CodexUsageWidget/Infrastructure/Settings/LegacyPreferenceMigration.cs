using System.Globalization;
using System.IO;
using System.Security;

namespace CodexUsageWidget.Infrastructure.Settings;

internal static class LegacyPreferenceMigration
{
    private const string Marker = ".legacy-preferences-imported";

    // A fixed allowlist keeps later files (including account state) out of migration.
    private static readonly (string FileName, string[] Values)[] Preferences =
    [
        ("display-mode.txt", ["taskbar", "widget"]),
        ("widget-density.txt", ["compact", "detailed"]),
        ("displayed-limit.txt", ["five-hour", "weekly", "most-constrained"]),
        ("theme.txt", ["system", "light", "dark"]),
        ("language.txt", ["system", "english", "simplified-chinese"]),
        ("time-format.txt", ["automatic", "24-hour", "12-hour"]),
        ("accent-palette.txt", ["blue", "violet", "teal", "emerald", "pink"]),
        ("detail-modules.txt", [])
    ];

    public static void ImportOnce() => ImportOnce(AppPaths.LegacyDataDirectory, AppPaths.LocalDataDirectory);

    internal static void ImportOnce(string legacyDirectory, string targetDirectory)
    {
        try
        {
            var marker = Path.Combine(targetDirectory, Marker);
            if (Directory.CreateDirectory(targetDirectory).Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                Path.Exists(marker))
            {
                return;
            }

            var complete = true;
            foreach (var (fileName, values) in Preferences)
            {
                try
                {
                    var destination = Path.Combine(targetDirectory, fileName);
                    if (Path.Exists(destination))
                    {
                        continue;
                    }

                    var value = LegacyWidgetFiles.ReadIfPresent(Path.Combine(legacyDirectory, fileName), 256)?.Trim();
                    if (value is not null && (fileName == "detail-modules.txt"
                        ? int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _)
                        : values.Contains(value, StringComparer.OrdinalIgnoreCase)))
                    {
                        WriteNewPreference(destination, value);
                    }
                }
                catch (InvalidDataException)
                {
                    // Skip links and oversized files without affecting other preferences.
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    // Retry transient failures on the next launch, keeping all existing settings.
                    complete = false;
                }
            }

            if (complete)
            {
                using var markerFile = File.Open(marker, FileMode.CreateNew, FileAccess.Write);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Import is optional. An unavailable settings folder must not block startup.
        }
    }

    private static void WriteNewPreference(string destination, string value)
    {
        var temporaryPath = $"{destination}.{Guid.NewGuid():N}.tmp";
        var file = File.Open(temporaryPath, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (file)
            using (var writer = new StreamWriter(file))
            {
                writer.Write(value);
            }

            File.Move(temporaryPath, destination, overwrite: false);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }
}
