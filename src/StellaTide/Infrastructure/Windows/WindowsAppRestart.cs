using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;

namespace StellaTide.Infrastructure.Windows;

internal static class WindowsAppRestart
{
    internal const string PreviewArgument = "--preview-usage";

    internal static bool TryLaunch(string? executable, bool usagePreview)
    {
        try
        {
            using var process = Process.Start(StartInfo(executable, usagePreview));
            return process is not null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or
            SecurityException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    internal static ProcessStartInfo StartInfo(string? executable, bool usagePreview)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable))
        {
            throw new NotSupportedException("Cannot locate the running application.");
        }
        // Inherit the working directory used for Codex hook discovery and relative CODEX_HOME.
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (string.Equals(Path.GetFileName(executable), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "StellaTide.dll"));
        }
        // Never replay arbitrary startup arguments or turn a usage preview into a live session.
        if (usagePreview)
        {
            start.ArgumentList.Add(PreviewArgument);
        }
        return start;
    }
}
