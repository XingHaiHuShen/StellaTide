using System.Globalization;
using System.IO;

namespace CodexUsageWidget.Infrastructure.Settings;

public sealed class DetailedViewSectionsStore
{
    private readonly string _path;

    public DetailedViewSectionsStore(string? path = null)
    {
        _path = Path.GetFullPath(path ?? AppPaths.DetailedViewSectionsFile);
    }

    public DetailedViewSections Load()
    {
        try
        {
            if (int.TryParse(
                File.ReadAllText(_path).Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var disabledSections))
            {
                return DetailedViewSections.All & ~(DetailedViewSections)disabledSections;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return DetailedViewSections.All;
    }

    public void Save(DetailedViewSections enabledSections)
    {
        var directory = Path.GetDirectoryName(_path)!;
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
        var disabledSections = DetailedViewSections.All & ~enabledSections;
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(
                temporaryPath,
                ((int)disabledSections).ToString(CultureInfo.InvariantCulture));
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
