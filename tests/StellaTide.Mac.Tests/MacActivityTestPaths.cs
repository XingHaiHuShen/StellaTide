using System.Text;
using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac.Tests;

internal static class MacActivityTestPaths
{
    internal static string NewDirectory()
    {
        string temp = OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath();
        string directory = Path.Combine(temp, Path.GetRandomFileName());
        CheckSocketPath(directory);
        return directory;
    }

    internal static MacActivityPaths Profile(string home)
    {
        var paths = MacActivityPaths.Resolve(home, null);
        if (SocketBytes(paths.Directory) <= 103) return paths;
        // Keep the real Codex home. Only the private test listener directory
        // needs a shorter name when the host's temp root is already deep.
        string directory = Path.Combine(home, "s");
        CheckSocketPath(directory);
        return paths with { Directory = directory };
    }

    internal static void CheckSocketPath(string directory)
    {
        int bytes = SocketBytes(directory);
        if (bytes > 103)
            throw new PathTooLongException($"Mac activity test socket needs {bytes} UTF-8 bytes (limit 103). " +
                "Set TEMP and TMP to a shorter directory before running the tests.");
    }

    private static int SocketBytes(string directory) => Encoding.UTF8.GetByteCount(Path.Combine(directory, "a.sock"));
}
