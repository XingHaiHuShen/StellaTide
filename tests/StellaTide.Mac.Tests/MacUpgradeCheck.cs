using System.Runtime.InteropServices;
using System.Security.Cryptography;
using StellaTide.Application.Updates;
using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Tests;

// Exercise the exact signed ZIP that will be offered for download. Use two
// distinct copies of the same build and simulate only the launch decision.
internal static class MacUpgradeCheck
{
    // Exercise the real LaunchServices command on the runner's own local build.
    // Deliberately withhold acceptance so the candidate quits before any queries.
    internal static async Task<int> CheckLaunchAsync(string app)
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(15) || RuntimeInformation.ProcessArchitecture != Architecture.Arm64 ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_TEMP") is not { Length: > 0 } root ||
            !Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(app) ||
            !Path.GetFullPath(app).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + "/",
                StringComparison.Ordinal) || Path.GetFileName(app) != "StellaTide.app")
            throw new InvalidOperationException("Expected a freshly built app in the Mac runner's temporary directory.");

        app = MacBundleVerifierCheck.PhysicalPath(Path.GetFullPath(app));
        var version = Program.VersionNumber;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        MacBundleVerifier.Verify(app, version, deadline.Token);
        bool matched = false;
        bool reachedCommit = false;
        var error = await Assert.ThrowsAsync<MacRelaunchException>(() =>
            MacRelaunch.OpenAsync(app, version, () => matched = true, deadline.Token, transfer: () =>
            {
                // Decline only after a second pass through the AppKit main loop.
                reachedCommit = true;
                throw new IOException("Simulated refusal at the commit point.");
            }));
        Assert.True(matched);
        Assert.True(reachedCommit);
        Assert.Equal(InstallIssue.Identity, error.Issue);
        Console.WriteLine("LaunchServices reached the expected app and version through the live AppKit event loop.");
        return 0;
    }

    internal static async Task<int> RunAsync(string package)
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(15) || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new PlatformNotSupportedException("Upgrade checks require Apple silicon macOS.");

        var zip = Path.GetFullPath(package);
        var version = Program.VersionNumber;
        Assert.Equal(MacGitHubUpdates.Package(version), Path.GetFileName(zip));
        var release = new UpdateRelease(version, "", new FileInfo(zip).Length, Digest(zip),
            new Uri($"https://github.com/XingHaiHuShen/StellaTide/releases/download/mac-v{version}/{Path.GetFileName(zip)}"));
        MacGitHubUpdates.ValidateSource(release);
        var temp = Directory.CreateTempSubdirectory("stellatide-upgrade-");
        try
        {
            var root = MacBundleVerifierCheck.PhysicalPath(temp.FullName);
            // Exercise both states on a disposable ZIP without inheriting
            // extended attributes from or modifying the published artifact.
            var download = Path.Combine(root, Path.GetFileName(zip));
            using (var input = File.OpenRead(zip))
            using (var output = File.Create(download))
                input.CopyTo(output);
            Assert.Throws<IOException>(() => MacUpdateInstaller.VerifyForFinder(download, release, CancellationToken.None));
            DownloadDestination.Quarantine(download);
            MacUpdateInstaller.VerifyForFinder(download, release, CancellationToken.None);
            Assert.Throws<InvalidDataException>(() => MacUpdateInstaller.VerifyForFinder(download,
                release with { Sha256 = new string('0', 64) }, CancellationToken.None));

            var app = Path.Combine(root, "StellaTide.app");
            MacUpdateArchive.Extract(zip, release, app, CancellationToken.None);
            MacBundleVerifierCheck.Run(app, version);
            var original = DarwinFile.LStat(app).Inode;
            foreach (bool accept in new[] { false, true })
            {
                using var swap = new BundleSwap(app);
                ulong candidate = 0;
                Task Open(string location, Version actual, CancellationToken token)
                {
                    Assert.Equal(app, location);
                    Assert.Equal(version, actual);
                    swap.VerifyForHandoff();
                    Assert.Equal(original, DarwinFile.LStat(swap.StagedApp).Inode);
                    candidate = DarwinFile.LStat(app).Inode;
                    Assert.NotEqual(original, candidate);
                    return accept ? Task.CompletedTask : Task.FromException(new IOException("Simulated launch refusal."));
                }

                var result = await MacUpdateInstaller.ApplyBundleAsync(swap, app, zip, release, Open, CancellationToken.None);
                Assert.Equal(accept ? UpdateStage.Installed : UpdateStage.ManualInstall, result.Stage);
                Assert.Equal(accept ? InstallIssue.None : InstallIssue.Launch, result.Issue);
                Assert.NotEqual(0UL, candidate);
                swap.Dispose();
                Assert.False(Path.Exists(Path.GetDirectoryName(swap.StagedApp)));
                Assert.Equal(accept ? candidate : original, DarwinFile.LStat(app).Inode);
                MacBundleVerifier.Verify(app, version, CancellationToken.None);
                MacBundleVerifier.RequireQuarantine(app);
            }
            Assert.Equal(release.Sha256, Digest(zip));
            Console.WriteLine("Verified the signed ZIP, quarantine, rollback and successful app exchange.");
            return 0;
        }
        finally { temp.Delete(recursive: true); }
    }

    private static string Digest(string zip)
    {
        using var stream = File.OpenRead(zip);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
