namespace StellaTide.Infrastructure.Settings;

public sealed class ThemePreferenceStore(string? path = null)
{
    private readonly string _path = path ?? AppPaths.ThemePreferenceFile;

    public ThemePreference Load() => AppearancePreferenceFile.Read(_path).ToLowerInvariant() switch
    {
        "light" => ThemePreference.Light,
        "dark" => ThemePreference.Dark,
        _ => ThemePreference.System
    };

    public void Save(ThemePreference preference) =>
        AppearancePreferenceFile.Write(_path, preference switch
        {
            ThemePreference.Light => "light",
            ThemePreference.Dark => "dark",
            _ => "system"
        });
}
