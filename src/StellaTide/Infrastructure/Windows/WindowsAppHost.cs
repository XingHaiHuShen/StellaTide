using System.Diagnostics.CodeAnalysis;
using System.IO;

namespace StellaTide.Infrastructure.Windows;

internal static class WindowsAppHost
{
    [UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "Copying the executable alone requires both the app and runtime to be bundled.")]
    internal static bool IsSelfContainedBundle() =>
        typeof(WindowsAppHost).Assembly.Location.Length == 0 && typeof(object).Assembly.Location.Length == 0;

    internal static string? EntryAssemblyArgument(string executable) =>
        string.Equals(Path.GetFileName(executable), "dotnet.exe", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(AppContext.BaseDirectory, "StellaTide.dll")
            : null;
}
