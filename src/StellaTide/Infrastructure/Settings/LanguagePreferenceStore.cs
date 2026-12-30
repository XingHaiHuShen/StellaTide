namespace StellaTide.Infrastructure.Settings;

public sealed class LanguagePreferenceStore(string? path = null)
{
    private readonly string _path = path ?? AppPaths.LanguagePreferenceFile;

    public LanguagePreference Load() => AppearancePreferenceFile.Read(_path).ToLowerInvariant() switch
    {
        "english" => LanguagePreference.English,
        "simplified-chinese" => LanguagePreference.SimplifiedChinese,
        _ => LanguagePreference.System
    };

    public void Save(LanguagePreference preference) =>
        AppearancePreferenceFile.Write(_path, preference switch
        {
            LanguagePreference.English => "english",
            LanguagePreference.SimplifiedChinese => "simplified-chinese",
            _ => "system"
        });
}
