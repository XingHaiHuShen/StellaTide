using System.IO;
using System.Security;
using System.Text;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Settings;

internal sealed class SourcePreferenceStore(string? directory = null)
{
    private const int MaximumBytes = 65536;
    private readonly string _directory = Path.GetFullPath(directory ?? AppPaths.LocalDataDirectory);
    private static readonly string[] PreviousSettings =
    [
        "display-mode.txt", "widget-density.txt", "scroll-bars.txt", "detail-modules.txt",
        "displayed-limit.txt", "theme.txt", "language.txt", "time-format.txt", "accent-palette.txt",
        "session-activity.txt", "auto-reset-accounts.txt", "update-check.txt", "update-token.bin",
        "activity-reminders.json", "pending-rate-limit-reset.json", "token-activity.cache"
    ];

    private string FilePath => Path.Combine(_directory, "data-sources.json");

    internal (SourcePreferences Preferences, bool Failed) LoadForStartup(bool upgrading, string legacyDirectory)
    {
        // Importing another widget's appearance is not consent to query Codex.
        var result = Load(upgrading);
        if (!result.Failed) LegacyPreferenceMigration.ImportOnce(legacyDirectory, _directory);
        return result;
    }

    internal (SourcePreferences Preferences, bool Failed) Load(bool upgrading)
    {
        try
        {
            // Log and migration directories are created even on a fresh install.
            // An existing, unreadable file is not evidence of consent to run Codex.
            if (LegacyWidgetFiles.ReadIfPresent(FilePath, MaximumBytes) is { } json)
                return SourcePreferences.TryParse(json, out var settings)
                    ? (settings, false) : (SourcePreferences.NewInstall, true);

            var initial = upgrading || PreviousSettings.Any(name => File.Exists(Path.Combine(_directory, name)))
                ? SourcePreferences.Legacy : SourcePreferences.NewInstall;
            // Persist an unfinished setup too. Changing theme or installing an
            // update before choosing a source must not count as opting in.
            return TrySave(initial) ? (initial, false) : (SourcePreferences.NewInstall, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or SecurityException)
        {
            return (SourcePreferences.NewInstall, true);
        }
    }

    internal bool TrySave(SourcePreferences preferences)
    {
        var json = preferences.Serialize();
        if (Encoding.UTF8.GetByteCount(json) > MaximumBytes ||
            !SourcePreferences.TryParse(json, out var check) || check != preferences) return false;

        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(_directory);
            if (File.GetAttributes(_directory).HasFlag(FileAttributes.ReparsePoint)) return false;
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(Encoding.UTF8.GetBytes(json));
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, FilePath, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { }
        }
    }
}
