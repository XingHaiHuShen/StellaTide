using StellaTide.Application;

namespace StellaTide.Infrastructure.Settings;

public sealed class TimeFormatPreferenceStore(string? path = null)
{
    private readonly string _path = path ?? AppPaths.TimeFormatPreferenceFile;

    public TimeFormatPreference Load() => AppearancePreferenceFile.Read(_path).ToLowerInvariant() switch
    {
        "24-hour" => TimeFormatPreference.TwentyFourHour,
        "12-hour" => TimeFormatPreference.TwelveHour,
        _ => TimeFormatPreference.Automatic
    };

    public void Save(TimeFormatPreference preference) =>
        AppearancePreferenceFile.Write(_path, preference switch
        {
            TimeFormatPreference.TwentyFourHour => "24-hour",
            TimeFormatPreference.TwelveHour => "12-hour",
            _ => "automatic"
        });
}
