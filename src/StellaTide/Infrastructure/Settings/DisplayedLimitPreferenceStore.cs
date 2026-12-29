using System.IO;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Settings;

// Read the pre-2.0 choice until the user pins a Codex limit in the source settings.
public sealed class DisplayedLimitPreferenceStore
{
    private readonly string _path;

    public DisplayedLimitPreferenceStore(string? path = null)
    {
        _path = path ?? AppPaths.DisplayedLimitPreferenceFile;
    }

    public DisplayedLimitPreference Load()
    {
        try
        {
            return File.ReadAllText(_path).Trim().ToLowerInvariant() switch
            {
                "weekly" => DisplayedLimitPreference.Weekly,
                "most-constrained" => DisplayedLimitPreference.MostConstrained,
                _ => DisplayedLimitPreference.FiveHour
            };
        }
        catch (IOException)
        {
            return DisplayedLimitPreference.FiveHour;
        }
        catch (UnauthorizedAccessException)
        {
            return DisplayedLimitPreference.FiveHour;
        }
    }
}
