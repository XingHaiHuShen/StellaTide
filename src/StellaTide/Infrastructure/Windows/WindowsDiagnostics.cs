using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.CSharp.RuntimeBinder;
using StellaTide.Localization;

namespace StellaTide.Infrastructure.Windows;

internal static class WindowsDiagnostics
{
    private const string Argument = "--diagnose";

    internal static int? TryRun(string[] args, string? executable, Func<int> run)
    {
        if (!args.Any(arg => arg.StartsWith(Argument, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        // Never let a malformed diagnostic command fall through to normal startup.
        if (args is not [Argument] || string.IsNullOrWhiteSpace(executable))
        {
            return -1;
        }
        IDisposable? diagnostic;
        try
        {
            diagnostic = WindowsUpdateGate.TryStartDiagnostic(executable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            return -1;
        }
        using (diagnostic)
        {
            // Even an error dialog would keep this executable mapped during an update.
            return diagnostic is null ? -1 : run();
        }
    }

    internal static bool TryLaunch() => TryLaunch(Environment.ProcessPath);

    internal static bool TryLaunch(string? executable)
    {
        try
        {
            var start = StartInfo(executable);
            using var diagnostic = WindowsUpdateGate.TryStartDiagnostic(start.FileName);
            if (diagnostic is null)
            {
                return false;
            }
            using var process = Process.Start(start);
            return process is not null;
        }
        catch (Exception ex) when (IsShellFailure(ex))
        {
            return false;
        }
    }

    internal static ProcessStartInfo StartInfo(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) ||
            !string.Equals(Path.GetFileName(executable), WindowsUpdateFiles.Executable, StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException("Start StellaTide from its executable to launch diagnostics.");
        }
        return new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            ArgumentList = { Argument }
        };
    }

    internal static bool TryCreateDesktopShortcut() =>
        TryCreateDesktopShortcut(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.ProcessPath);

    internal static bool TryCreateDesktopShortcut(string desktop, string? executable)
    {
        try
        {
            CreateShortcut(desktop, StartInfo(executable));
            return true;
        }
        catch (Exception ex) when (IsShellFailure(ex))
        {
            return false;
        }
    }

    private static bool IsShellFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException or ExternalException or
            InvalidOperationException or NotSupportedException or RuntimeBinderException or WaitHandleCannotBeOpenedException;

    private static void CreateShortcut(string desktop, ProcessStartInfo start)
    {
        if (!Path.IsPathFullyQualified(desktop) || !Directory.Exists(desktop))
        {
            throw new DirectoryNotFoundException("Desktop unavailable.");
        }

        // Shortcut.Save overwrites by default. Publish a staged link with an
        // exclusive move so a concurrent desktop change cannot lose a user file.
        var staged = Path.Combine(desktop, $".{Guid.NewGuid():N}.lnk");
        try
        {
            SaveShortcut(staged, start);
            var shortcutName = Strings.Get("Diagnostics_Title");
            for (var index = 1; ; index++)
            {
                var suffix = index == 1 ? string.Empty : $" ({index})";
                var destination = Path.Combine(desktop, shortcutName + suffix + ".lnk");
                try
                {
                    File.Move(staged, destination);
                    return;
                }
                catch (IOException) when (Path.Exists(destination))
                {
                    // Keep existing links, even if they point to another installation.
                }
            }
        }
        finally
        {
            if (File.Exists(staged))
            {
                File.Delete(staged);
            }
        }
    }

    private static void SaveShortcut(string path, ProcessStartInfo start)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new NotSupportedException("Shortcut creation is unavailable.");
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic link = shell.CreateShortcut(path);
            try
            {
                link.TargetPath = start.FileName;
                link.Arguments = Argument;
                link.WorkingDirectory = start.WorkingDirectory;
                link.Save();
            }
            finally
            {
                Marshal.ReleaseComObject(link);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(shell);
        }
    }
}
