namespace StellaTide.Infrastructure.Settings;

public sealed class WidgetDensityStore(string? path = null)
{
    private readonly string _path = path ?? AppPaths.WidgetDensityFile;

    public WidgetDensity Load() =>
        AppearancePreferenceFile.Read(_path).Equals("detailed", StringComparison.OrdinalIgnoreCase)
            ? WidgetDensity.Detailed
            : WidgetDensity.Compact;

    public void Save(WidgetDensity density) =>
        AppearancePreferenceFile.Write(_path, density == WidgetDensity.Detailed ? "detailed" : "compact");
}
