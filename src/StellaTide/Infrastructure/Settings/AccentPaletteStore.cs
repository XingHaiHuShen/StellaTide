namespace StellaTide.Infrastructure.Settings;

public sealed class AccentPaletteStore(string? path = null)
{
    private readonly string _path = path ?? AppPaths.AccentPaletteFile;

    public AccentPalette Load() => AppearancePreferenceFile.Read(_path).ToLowerInvariant() switch
    {
        "violet" => AccentPalette.Violet,
        "teal" => AccentPalette.Teal,
        "emerald" => AccentPalette.Emerald,
        "pink" => AccentPalette.Pink,
        _ => AccentPalette.Blue
    };

    public void Save(AccentPalette palette) =>
        AppearancePreferenceFile.Write(_path, palette.ToString().ToLowerInvariant());
}
