using System.IO;

namespace CodexUsageWidget.Infrastructure;

internal static class CodexHomeDirectory
{
    public static string Resolve()
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        return string.IsNullOrWhiteSpace(home)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")
            : Path.GetFullPath(home);
    }
}
