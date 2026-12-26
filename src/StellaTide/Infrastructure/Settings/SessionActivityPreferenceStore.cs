using System.IO;
using System.Security;

namespace StellaTide.Infrastructure.Settings;

internal sealed class SessionActivityPreferenceStore(string? path = null)
{
    private readonly string _path = Path.GetFullPath(path ?? Path.Combine(AppPaths.LocalDataDirectory, "session-activity.txt"));

    public bool Load()
    {
        try
        {
            return File.ReadAllText(_path).Trim() == "true";
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Existing Windows installations monitored sessions by default.
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    public void Save(bool enabled)
    {
        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(temporary, enabled ? "true" : "false");
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new IOException("Could not save the session monitoring preference.", ex);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
        }
    }
}
