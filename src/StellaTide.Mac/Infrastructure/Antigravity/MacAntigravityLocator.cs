using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using Microsoft.Win32.SafeHandles;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Infrastructure.Antigravity;

internal static class MacAntigravityLocator
{
    // agy 1.6.4 darwin_arm64.json, build 4620199824064512. Hash the executable
    // inside the verified tar.gz: Google's signed identifier "cli" is generic.
    private const long Length = 315470000;
    private const string Sha512 = "f86fdb008b604bbf04696cdc5b78074165425ec6db4977ca3aa1ae741db6a5c8" +
        "e5959b1f727fc27fe5b409d9bb2d2ce868e18bb762f51f59b88f01bbc2bc9bac";
    private const string Requirement = "anchor apple generic and identifier \"cli\" and " +
        "certificate 1[field.1.2.840.113635.100.6.2.6] exists and " +
        "certificate leaf[field.1.2.840.113635.100.6.1.13] exists and " +
        "certificate leaf[subject.OU] = \"EQHXZ8M8AV\"";

    internal static AntigravityExecutable Locate(string? explicitPath, CancellationToken cancellationToken) =>
        AntigravityLocator.Locate(explicitPath, "agy", () => AntigravityLocator.Directories(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolderOption.DoNotVerify), ".local", "bin")), Open, cancellationToken);

    private static DarwinFile.StatData Inspect(string path)
    {
        try { return DarwinFile.LStat(path); }
        catch (IOException error) when (error.HResult == 2 /* ENOENT */) { throw new FileNotFoundException(); }
    }

    private static bool SafeDirectory(string path)
    {
        var entry = Inspect(path);
        var mode = (UnixFileMode)entry.Mode;
        // /Applications is normally writable by the local admin group.
        return (entry.Mode & 0xf000) == 0x4000 && (entry.Uid == 0 || entry.Uid == DarwinFile.CurrentUid) &&
            (mode & UnixFileMode.OtherWrite) == 0 &&
            ((mode & UnixFileMode.GroupWrite) == 0 || path == "/Applications" && entry.Uid == 0);
    }

    private static AntigravityExecutable? Open(string path, CancellationToken token)
    {
        if (!AntigravityLocator.CheckDirectories(path, SafeDirectory)) return null;
        var entry = Inspect(path);
        var mode = (UnixFileMode)entry.Mode;
        const UnixFileMode forbidden = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite |
            UnixFileMode.SetUser | UnixFileMode.SetGroup;
        var execute = entry.Uid == DarwinFile.CurrentUid ? UnixFileMode.UserExecute : UnixFileMode.OtherExecute;
        if ((entry.Mode & 0xf000) != 0x8000 || entry.Links != 1 || entry.Uid != 0 && entry.Uid != DarwinFile.CurrentUid ||
            (mode & forbidden) != 0 || (mode & execute) == 0) throw new SecurityException();

        const int flags = 0x20000000 | 0x01000000 | 0x0004; // O_NOFOLLOW_ANY | O_CLOEXEC | O_NONBLOCK
        var fd = DarwinFile.Open(path, flags);
        if (fd < 0) throw new SecurityException();
        var file = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            void Verify()
            {
                if (file.IsClosed || !AntigravityLocator.CheckDirectories(path, SafeDirectory) ||
                    !SameFile(entry, DarwinFile.Stat(file)) || !SameFile(entry, Inspect(path)))
                    throw new SecurityException();
            }
            Verify();
            AntigravityLocator.VerifyDigest(file, Length, Sha512, token);
            VerifySignature(path, token);
            Verify();
            return new(path, file, Verify);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static bool SameFile(DarwinFile.StatData original, DarwinFile.StatData current) =>
        original.Device == current.Device && original.Inode == current.Inode &&
        original.Mode == current.Mode && original.Uid == current.Uid && original.Links == current.Links &&
        original.ChangeSeconds == current.ChangeSeconds && original.ChangeNanoseconds == current.ChangeNanoseconds;

    internal static ProcessStartInfo SignatureCheck(string path) => new("/usr/bin/codesign")
    {
        UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        ArgumentList = { "--verify", "--strict", "-R=" + Requirement, path }
    };

    private static void VerifySignature(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var verifier = Process.Start(SignatureCheck(path)) ?? throw new SecurityException();
            try
            {
                Task.WhenAll(verifier.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token),
                    verifier.StandardError.BaseStream.CopyToAsync(Stream.Null, token), verifier.WaitForExitAsync(token))
                    .WaitAsync(TimeSpan.FromSeconds(10), token).GetAwaiter().GetResult();
                if (verifier.ExitCode != 0) throw new SecurityException();
            }
            finally
            {
                if (!verifier.HasExited) verifier.Kill();
            }
        }
        catch (Win32Exception) { throw new SecurityException(); }
    }
}
