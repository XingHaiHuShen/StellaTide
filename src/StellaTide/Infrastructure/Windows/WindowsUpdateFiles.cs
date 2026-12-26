using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using StellaTide.Application.Updates;

namespace StellaTide.Infrastructure.Windows;

internal sealed class WindowsUpdateFiles
{
    internal const string Executable = "StellaTide.exe";
    // Install the executable last. This order is also used for the handoff's SHA-256 digests.
    private static readonly string[] PackageNames = ["LICENSE", "README.md", Executable];
    internal static ReadOnlySpan<string> Names => PackageNames;
    internal static int HashBytes => Names.Length * SHA256.HashSizeInBytes;

    private readonly string _root;
    internal string Backup { get; }
    internal string Incoming => Path.Combine(Backup, "incoming");
    internal string Target => Path.Combine(_root, Executable);
    internal string Helper => Path.Combine(Backup, Executable);
    internal string PipeName => "StellaTide.Update." + Path.GetFileName(Backup);

    private WindowsUpdateFiles(string root, string backup)
    {
        _root = root;
        Backup = backup;
    }

    internal static WindowsUpdateFiles Create(string executable)
    {
        var root = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        var backups = Path.Combine(root, "backup");
        var files = new WindowsUpdateFiles(root, Path.Combine(backups, Guid.NewGuid().ToString("N")));
        files.CheckTargetsAvailable();
        Directory.CreateDirectory(backups);
        RequireDirectory(backups);
        Directory.CreateDirectory(files.Incoming);
        RequireDirectory(files.Incoming);
        return files;
    }

    internal void CheckTargetsAvailable()
    {
        RequireDirectory(_root);
        foreach (var name in Names)
        {
            var path = Path.Combine(_root, name);
            if (!RequireFile(path, optional: name != Executable))
            {
                continue;
            }

            // The running bundle holds a read handle. Match VerifyOriginal's sharing
            // on the EXE and also check rename access. File.Replace only needs
            // delete sharing on the old documents, which we never read.
            const uint readAccess = 0x80000000;
            const uint deleteAccess = 0x00010000;
            const uint openReparsePoint = 0x00200000;
            var access = name == Executable ? readAccess | deleteAccess : deleteAccess;
            var share = name == Executable ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete;
            using var handle = CreateFile(path, access, share, IntPtr.Zero, FileMode.Open, openReparsePoint, IntPtr.Zero);
            // Only sharing and lock violations confirm a conflict. Other errors
            // (such as an ACL denying this probe) follow the normal install path.
            if (handle.IsInvalid && IsSharingConflict(Marshal.GetLastPInvokeError()))
            {
                throw new UpdateBlockedException(UpdateBlocker.FileInUse);
            }
        }
    }

    private static bool IsSharingConflict(int error) => error is 32 or 33;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string path, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

    internal static WindowsUpdateFiles FromHelper(string executable)
    {
        var backup = Directory.GetParent(Path.GetFullPath(executable))!;
        if (!Guid.TryParseExact(backup.Name, "N", out _) ||
            !string.Equals(backup.Parent?.Name, "backup", StringComparison.OrdinalIgnoreCase) ||
            backup.Parent?.Parent is not { } root || Path.GetFileName(executable) != Executable)
        {
            throw new IOException("Invalid installation layout.");
        }
        return new WindowsUpdateFiles(root.FullName, backup.FullName);
    }

    internal static void RequireDirectory(string path)
    {
        // Inspect ancestors too. A junction in backup/ or above the install would escape the intended tree.
        for (var directory = new DirectoryInfo(path); directory != null; directory = directory.Parent)
        {
            if ((File.GetAttributes(directory.FullName) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) !=
                FileAttributes.Directory)
            {
                throw new IOException("Update paths must be ordinary directories.");
            }
        }
    }

    internal static bool RequireFile(string path, bool optional = false)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                throw new IOException("Update paths must be ordinary files.");
            }
            return true;
        }
        catch (FileNotFoundException) when (optional)
        {
            return false;
        }
    }

    internal FileStream CopyHelper()
    {
        RequireDirectory(Backup);
        FileStream? image = null;
        try
        {
            File.Copy(Target, Helper);
            image = File.OpenRead(Helper);
            VerifyOriginal();
            return image;
        }
        catch (Exception ex)
        {
            image?.Dispose();
            // Byte-range locks can allow opening the EXE but block copying or hashing it.
            if (ex is IOException && IsSharingConflict(ex.HResult & 0xffff))
            {
                throw new UpdateBlockedException(UpdateBlocker.FileInUse);
            }
            throw;
        }
    }

    internal void VerifyOriginal()
    {
        RequireDirectory(Backup);
        RequireFile(Helper);
        RequireFile(Target);
        using var helper = File.OpenRead(Helper);
        using var target = File.OpenRead(Target);
        if (helper.Length != target.Length || !SHA256.HashData(helper).AsSpan().SequenceEqual(SHA256.HashData(target)))
        {
            throw new IOException("The installed application changed during the update.");
        }
    }

    internal void VerifyPrepared(byte[] hashes)
    {
        VerifyOriginal();
        RequireDirectory(Incoming);
        for (var i = 0; i < Names.Length; i++)
        {
            RequireFile(Path.Combine(_root, Names[i]), optional: Names[i] != Executable);
            if (Names[i] != Executable && RequireFile(Path.Combine(Backup, Names[i]), optional: true))
            {
                throw new IOException("Unexpected backup contents.");
            }
            VerifyFile(Path.Combine(Incoming, Names[i]), hashes, i);
        }
    }

    private static void VerifyFile(string path, byte[] hashes, int index)
    {
        RequireFile(path);
        using var file = File.OpenRead(path);
        if (!SHA256.HashData(file).AsSpan().SequenceEqual(
            hashes.AsSpan(index * SHA256.HashSizeInBytes, SHA256.HashSizeInBytes)))
        {
            throw new IOException("Update contents changed after verification.");
        }
    }

    internal bool Apply(byte[] hashes, Func<string, bool> startReplacement)
    {
        var installed = 0;
        try
        {
            VerifyPrepared(hashes);
            foreach (var name in Names)
            {
                RequireDirectory(Incoming);
                var destination = Path.Combine(_root, name);
                var source = Path.Combine(Incoming, name);
                RequireFile(source);
                if (name != Executable && RequireFile(destination, optional: true))
                {
                    File.Replace(source, destination, Path.Combine(Backup, name));
                }
                else
                {
                    // The running helper already is the executable's backup.
                    MoveIntoPlace(source, destination, overwrite: name == Executable);
                }
                installed++;
                if (name != Executable)
                {
                    VerifyFile(destination, hashes, installed - 1);
                }
            }
            using var imageLock = File.OpenRead(Target);
            VerifyFile(Target, hashes, installed - 1);
            if (startReplacement(Target))
            {
                DiscardIncoming();
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            // Restore only files this attempt actually replaced.
        }

        if (installed == Names.Length)
        {
            RequireDirectory(Incoming);
            RequireFile(Target);
            RequireFile(Helper);
            var copy = Path.Combine(Incoming, Executable);
            File.Copy(Helper, copy);
            MoveIntoPlace(copy, Target, overwrite: true);
            installed--;
        }
        for (var i = installed - 1; i >= 0; i--)
        {
            try
            {
                var destination = Path.Combine(_root, Names[i]);
                var backup = Path.Combine(Backup, Names[i]);
                RequireDirectory(Backup);
                RequireFile(destination);
                if (RequireFile(backup, optional: true))
                {
                    File.Move(backup, destination, overwrite: true);
                }
                else
                {
                    VerifyFile(destination, hashes, i);
                    File.Delete(destination);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep a locked document's old copy in backup and still restart the verified original.
            }
        }
        DiscardIncoming();
        return false;
    }

    private static void MoveIntoPlace(string source, string destination, bool overwrite)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite);
                return;
            }
            catch (Exception ex) when (overwrite && attempt < 20 &&
                ex is IOException or UnauthorizedAccessException && (ex.HResult & 0xFFFF) is 5 or 32)
            {
                // A short-lived activity hook can still have the same executable mapped.
                Thread.Sleep(100);
            }
        }
    }

    internal void DiscardIncoming()
    {
        try
        {
            RequireDirectory(Incoming);
            foreach (var name in Names)
            {
                var file = Path.Combine(Incoming, name);
                if (RequireFile(file, optional: true))
                {
                    File.Delete(file);
                }
            }
            Directory.Delete(Incoming);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leave locked files or an unexpectedly changed directory untouched.
        }
    }

    internal void DiscardPreparedFiles()
    {
        DiscardIncoming();
        try
        {
            RequireDirectory(Backup);
            if (RequireFile(Helper, optional: true))
            {
                File.Delete(Helper);
            }
            Directory.Delete(Backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An interrupted handoff can leave the assistant executable in use briefly.
        }
    }
}
