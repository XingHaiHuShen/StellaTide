using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Infrastructure;

internal static class MacActivityDirectory
{
    // Allow missing directories before the first install. Existing components must
    // be real directories that another user cannot redirect during a file operation.
    internal static void CheckPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path || Path.GetPathRoot(path) == path)
            throw new IOException("Invalid activity directory.");
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current.FullName); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("Expected an activity directory without links.");
            if (!OperatingSystem.IsMacOS()) continue;
            var info = DarwinFile.LStat(current.FullName);
            // Root's sticky /private/tmp is safe for per-user test directories.
            if (info.Uid != 0 && info.Uid != DarwinFile.CurrentUid ||
                (info.Mode & 0x12) != 0 && !(info.Uid == 0 && (info.Mode & 0x200) != 0))
                throw new IOException("Unsafe activity directory.");
        }
    }
}
