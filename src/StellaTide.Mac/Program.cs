using System.Globalization;
using System.Runtime.InteropServices;
using StellaTide.Localization;
using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac;

internal static class Program
{
    // The updater, handoff and diagnostic must identify this app, not a shared library.
    internal static readonly Version VersionNumber = new(typeof(Program).Assembly.GetName().Version!.ToString(3));

    internal static bool Chinese => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";

    // AppKit owns the original process thread for the entire event loop.
    public static int Main(string[] args)
    {
        // A hook is a short-lived observer. It must never open AppKit, query
        // an account or print an approval decision, including on bad input.
        if (args.Length > 0 && args[0] is "--activity-hook" or "--activity-permission")
        {
            if (args.Length == 1 && OperatingSystem.IsMacOSVersionAtLeast(15) &&
                RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            {
                try
                {
                    bool permission = args[0] == "--activity-permission";
                    MacActivitySignals.RunHookAsync(MacActivityPaths.Current().Directory, permission,
                        Console.OpenStandardInput(), permission ? Stream.Null : Console.OpenStandardOutput())
                        .GetAwaiter().GetResult();
                }
                catch (Exception) { }
            }
            return 0;
        }

        if (!OperatingSystem.IsMacOSVersionAtLeast(15) ||
            RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
        {
            Console.Error.WriteLine(Chinese ? "需要配备 Apple 芯片的 Mac 和 macOS 15 或更高版本。" :
                "Requires an Apple silicon Mac with macOS 15 or later.");
            return 2;
        }

        try
        {
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo(Chinese ? "zh-CN" : "en-US"),
                CultureInfo.CurrentCulture);
            using var app = new MenuApplication(MacRelaunch.Parse(args));
            app.Run();
            return 0;
        }
        catch (Exception)
        {
            // Launch failures can include local paths. Only a stable code may reach stderr.
            Console.Error.WriteLine("StellaTide · MAC_START_FAILED");
            return 1;
        }
    }
}
