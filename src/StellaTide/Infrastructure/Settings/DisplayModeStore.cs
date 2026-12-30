namespace StellaTide.Infrastructure.Settings;

public sealed class DisplayModeStore(string? path = null)
{
    private readonly string _path = path ?? AppPaths.DisplayModeFile;

    public WidgetDisplayMode Load() =>
        AppearancePreferenceFile.Read(_path).Equals("taskbar", StringComparison.OrdinalIgnoreCase)
            ? WidgetDisplayMode.TaskbarIndicator
            : WidgetDisplayMode.DesktopWidget;

    public void Save(WidgetDisplayMode mode) =>
        AppearancePreferenceFile.Write(_path, mode == WidgetDisplayMode.TaskbarIndicator ? "taskbar" : "widget");
}
