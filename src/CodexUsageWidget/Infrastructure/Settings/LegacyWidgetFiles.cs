using System.IO;

namespace CodexUsageWidget.Infrastructure.Settings;

internal static class LegacyWidgetFiles
{
    // Legacy preferences and unfinished resets belong to the other app. Only read
    // regular, bounded files directly under its data directory, never its links.
    public static string? ReadIfPresent(string path, int maximumBytes)
    {
        try
        {
            if (File.GetAttributes(Path.GetDirectoryName(path)!).HasFlag(FileAttributes.ReparsePoint) ||
                (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                throw new InvalidDataException("The legacy setting is not a regular file.");
            }

            // The original widget atomically replaces its pending reset file.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > maximumBytes)
            {
                throw new InvalidDataException("The legacy setting is too large.");
            }

            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }
}
