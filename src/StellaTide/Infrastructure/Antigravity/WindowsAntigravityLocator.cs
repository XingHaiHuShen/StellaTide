using System.IO;
using System.Security;
using Microsoft.Win32.SafeHandles;
using StellaTide.Infrastructure.Windows;

namespace StellaTide.Infrastructure.Antigravity;

internal static class WindowsAntigravityLocator
{
    // Google's agy 1.6.4 windows_amd64.json, build 4620199824064512.
    // The signed PE has no product or original filename metadata. Accepting
    // the signer alone would also accept unrelated Google executables.
    private const long Length = 335365632;
    private const string Sha512 = "23a63ac81eac53b55b62f41638b684a38c80a961a875999e71a14279e6e33858" +
        "2264a270c1fa09871006522839c3af8dd1e22a980f14e6e6728c90fced14bb2c";

    internal static AntigravityExecutable Locate(string? explicitPath, CancellationToken cancellationToken) =>
        AntigravityLocator.Locate(explicitPath, "agy.exe", () => AntigravityLocator.Directories(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify), "agy", "bin")), Open, cancellationToken);

    private static bool SafeDirectory(string path)
    {
        if (Path.EndsInDirectorySeparator(path) && new DriveInfo(path).DriveType != DriveType.Fixed) return false;
        return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
    }

    private static SafeFileHandle OpenFile(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new SecurityException();
        return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static AntigravityExecutable? Open(string path, CancellationToken token)
    {
        if (!AntigravityLocator.CheckDirectories(path, SafeDirectory)) return null;
        var file = OpenFile(path);
        try
        {
            var identity = WindowsFileIdentity.Read(file);
            AntigravityLocator.VerifyDigest(file, Length, Sha512, token);
            // Keep writers and replacement opens out through process startup.
            // Recheck the path itself before each command using this lease.
            return new(path, file, () =>
            {
                if (file.IsClosed || !AntigravityLocator.CheckDirectories(path, SafeDirectory)) throw new SecurityException();
                using var current = OpenFile(path);
                if (WindowsFileIdentity.Read(current) != identity) throw new SecurityException();
            });
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}
