using System.IO;

namespace StellaTide.Infrastructure.Settings;

internal sealed class UpdatePreferenceStore(string? path = null)
{
    private readonly string _path = Path.GetFullPath(path ?? Path.Combine(AppPaths.LocalDataDirectory, "update-check.txt"));

    public bool CheckOnStartup()
    {
        try
        {
            return File.ReadAllText(_path).Trim() == "startup";
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public bool TrySave(bool enabled)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, enabled ? "startup" : "manual");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
