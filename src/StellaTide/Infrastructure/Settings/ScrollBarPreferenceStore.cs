using System.IO;

namespace StellaTide.Infrastructure.Settings;

internal sealed class ScrollBarPreferenceStore(string? path = null)
{
    private readonly string _path = Path.GetFullPath(path ?? AppPaths.ScrollBarPreferenceFile);

    public bool LoadHidden()
    {
        try
        {
            return File.ReadAllText(_path).Trim().Equals("hidden", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void SaveHidden(bool hidden)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, hidden ? "hidden" : "auto");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the current session's choice if settings cannot be written.
        }
    }
}
