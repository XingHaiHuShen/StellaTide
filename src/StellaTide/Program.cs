using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using StellaTide.Infrastructure;
using StellaTide.Infrastructure.Codex.Hooks;
using StellaTide.Infrastructure.Settings;
using StellaTide.Infrastructure.Windows;
using StellaTide.Localization;
using StellaTide.Views;

namespace StellaTide;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == WindowsUpdateInstaller.HelperArgument)
        {
            return args.Length == 1 ? WindowsUpdateInstaller.RunHelper() : -1;
        }

        if (CodexActivityCommandLine.IsCommandMode(args))
        {
            return CodexActivityCommandLine.RunAsync(args).GetAwaiter().GetResult();
        }

        if (WindowsDiagnostics.TryRun(args, Environment.ProcessPath, DiagnosticsWindow.Run) is { } diagnosticResult)
        {
            return diagnosticResult;
        }

        try
        {
            if (TryRelaunchFromStableLocation(args))
            {
                return 0;
            }
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or SecurityException or Win32Exception)
        {
            _ = new AppLanguageController(new LanguagePreferenceStore());
            System.Windows.MessageBox.Show(
                Strings.Format("App_InstallFailure", ex.Message),
                Strings.Get("App_Name"),
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
            return -1;
        }

#if DEBUG || USAGE_PREVIEW
        if (!args.Contains("--preview-usage", StringComparer.OrdinalIgnoreCase))
        {
            LegacyPreferenceMigration.ImportOnce();
        }
#else
        LegacyPreferenceMigration.ImportOnce();
#endif

        var application = new App();
        application.InitializeComponent();
        return application.Run();
    }

    private static bool TryRelaunchFromStableLocation(IReadOnlyCollection<string> arguments)
    {
        var currentPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentPath))
        {
            return false;
        }

        var localApplicationData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        var temporaryRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetTempPath(),
            Path.Combine(localApplicationData, "Temp")
        };
        var version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        if (!PortableAppInstaller.TryInstallFromTemporaryLocation(
                currentPath,
                temporaryRoots,
                AppPaths.LocalDataDirectory,
                version,
                out var installedPath))
        {
            return false;
        }

        var startInfo = new ProcessStartInfo(installedPath)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(installedPath)!
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (Process.Start(startInfo) is null)
        {
            throw new Win32Exception("Windows did not start the installed application.");
        }

        return true;
    }
}
