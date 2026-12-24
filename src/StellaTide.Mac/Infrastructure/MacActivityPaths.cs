using System.Security.Cryptography;
using System.Text;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Infrastructure;

internal sealed record MacActivityPaths(string CodexHome, string Directory)
{
    internal static MacActivityPaths Current()
    {
        var home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(home)) home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Resolve(home, Environment.GetEnvironmentVariable("CODEX_HOME"));
    }

    internal static MacActivityPaths Resolve(string home, string? codexHome)
    {
        // Finder and a hook can have different working directories. Never interpret
        // a relative override in either process or mix two CLI profiles' reminders.
        if (!Path.IsPathFullyQualified(home)) throw new IOException();
        if (string.IsNullOrWhiteSpace(codexHome)) codexHome = Path.Combine(home, ".codex");
        if (!Path.IsPathFullyQualified(codexHome)) throw new IOException();
        codexHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(codexHome));
        var profile = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(codexHome)))[..16];
        return new(codexHome, Path.Combine(Path.GetFullPath(home), ".stellatide", profile));
    }

    internal static string InstalledExecutable()
    {
        try
        {
            return Path.Combine(MacBundleVerifier.CurrentApp(), MacBundleVerifier.Executable);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return string.Empty;
        }
    }
}
