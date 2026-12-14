using System.ComponentModel;
using System.Diagnostics;

namespace StellaTide.Infrastructure.Windows;

internal static class GitHubReleaseLauncher
{
    internal const string RepositoryUrl = "https://github.com/XingHaiHuShen/StellaTide";
    internal const string ReleasesUrl = RepositoryUrl + "/releases";
    internal const string LicenseUrl = RepositoryUrl + "/blob/main/LICENSE";
    internal const string CreateTokenUrl = "https://github.com/settings/personal-access-tokens/new?name=StellaTide";

    public static bool TryCreateToken() => TryOpen(CreateTokenUrl);

    public static bool TryOpenReleases() => TryOpen(ReleasesUrl);

    public static bool TryOpenRepository() => TryOpen(RepositoryUrl);

    public static bool TryOpenLicense() => TryOpen(LicenseUrl);

    private static bool TryOpen(string url)
    {
        try
        {
            var startInfo = new ProcessStartInfo(url)
            {
                UseShellExecute = true
            };

            using var process = Process.Start(startInfo);
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
