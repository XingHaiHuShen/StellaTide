using System.Globalization;
using System.IO;
using StellaTide.Application.Plugins;

namespace StellaTide.Infrastructure.Settings;

public sealed class DetailedViewSectionsStore
{
    private readonly string _path;

    public DetailedViewSectionsStore(string? path = null)
    {
        _path = Path.GetFullPath(path ?? AppPaths.DetailedViewSectionsFile);
    }

    internal PluginSelection Load()
    {
        try
        {
            if (int.TryParse(
                File.ReadAllText(_path).Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var disabledMask))
            {
                return new PluginSelection(disabledMask);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return default;
    }

    internal void Save(PluginSelection selection)
    {
        var directory = Path.GetDirectoryName(_path)!;
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(
                temporaryPath,
                selection.DisabledMask.ToString(CultureInfo.InvariantCulture));
            File.Move(temporaryPath, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            TryDeleteTemporaryFile(temporaryPath);
        }
    }

    private static void TryDeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
