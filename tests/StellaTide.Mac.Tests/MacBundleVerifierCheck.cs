using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Tests;

internal static class MacBundleVerifierCheck
{
    // Darwin may spell the temporary directory via /var or /tmp symlinks.
    internal static string PhysicalPath(string path) => OperatingSystem.IsMacOS() &&
        (path.StartsWith("/var/", StringComparison.Ordinal) || path.StartsWith("/tmp/", StringComparison.Ordinal))
        ? "/private" + path : path;

    // Use a separate disposable copy. Leave the system quarantine in place after the check.
    internal static void Run(string app, Version version)
    {
        static bool InTemporaryFolder(string path, string? root) => !string.IsNullOrEmpty(root) &&
            path.StartsWith(Path.TrimEndingDirectorySeparator(PhysicalPath(Path.GetFullPath(root))) + "/", StringComparison.Ordinal);

        if (!OperatingSystem.IsMacOSVersionAtLeast(15) ||
            (!InTemporaryFolder(app, Environment.GetEnvironmentVariable("RUNNER_TEMP")) &&
             !InTemporaryFolder(app, Path.GetTempPath())) ||
            Environment.ProcessPath?.StartsWith(app + "/", StringComparison.Ordinal) == true)
            throw new InvalidOperationException("Expected an isolated Mac preview in a temporary folder.");

        void Verify() => MacBundleVerifier.Verify(app, version, CancellationToken.None);
        Verify();
        Assert.Throws<OperationCanceledException>(() => MacBundleVerifier.Verify(app, version, new(true)));
        Assert.Throws<InvalidDataException>(() => MacBundleVerifier.Verify(app, new Version(999, 0, 0), CancellationToken.None));

        string extra = Path.Combine(app, "Contents", "Resources", ".user-file");
        using (new FileStream(extra, FileMode.CreateNew)) { }
        try
        {
            Assert.Throws<InvalidDataException>(Verify);
            Assert.True(File.Exists(extra));
        }
        finally
        {
            File.Delete(extra);
        }

        string binary = Path.Combine(app, MacBundleVerifier.Executable);
        var mode = File.GetUnixFileMode(binary);
        try
        {
            File.SetUnixFileMode(binary, mode & ~UnixFileMode.UserExecute);
            Assert.Throws<InvalidDataException>(Verify);
        }
        finally
        {
            File.SetUnixFileMode(binary, mode);
        }

        // Keep the manifest, permissions and Mach-O unchanged: the resource seal must fail.
        string icon = Path.Combine(app, "Contents/Resources/StellaTide.icns");
        var length = new FileInfo(icon).Length;
        try
        {
            using (var append = File.Open(icon, FileMode.Append)) append.WriteByte(0);
            Assert.Throws<InvalidDataException>(Verify);
        }
        finally
        {
            using var restore = File.OpenWrite(icon);
            restore.SetLength(length);
        }

        MacBundleVerifier.Quarantine(app);
        MacBundleVerifier.RequireQuarantine(app);
        Verify();
        Console.WriteLine("Verified Mac bundle identity, permissions, resource seal and quarantine.");
    }
}
