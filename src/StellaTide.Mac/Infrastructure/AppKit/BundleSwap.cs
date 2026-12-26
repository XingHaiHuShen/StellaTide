using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace StellaTide.Mac.Infrastructure.AppKit;

internal static class DarwinFile
{
    internal const int NoLinks = 0x0800; // AT_SYMLINK_NOFOLLOW_ANY (Darwin)

    // Darwin arm64 uses the 64-bit inode ABI without the x86_64 $INODE64 suffix.
    // Keep the complete struct stat size, including fields omitted below.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    internal readonly struct StatData
    {
        [FieldOffset(0)] internal readonly int Device;
        [FieldOffset(4)] internal readonly ushort Mode;
        [FieldOffset(6)] internal readonly ushort Links;
        [FieldOffset(8)] internal readonly ulong Inode;
        [FieldOffset(16)] internal readonly uint Uid;
        // st_ctimespec (metadata change time), distinct from mtime and birth time.
        [FieldOffset(64)] internal readonly long ChangeSeconds;
        [FieldOffset(72)] internal readonly long ChangeNanoseconds;
    }

    // Only for existing paths. Do not pass O_CREAT: arm64's variadic mode
    // argument would require a different calling convention.
    [DllImport("libc", EntryPoint = "open", ExactSpelling = true, SetLastError = true,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    internal static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fstat", ExactSpelling = true, SetLastError = true)]
    private static extern int FileStat(SafeFileHandle handle, out StatData data);

    [DllImport("libc", EntryPoint = "lstat", ExactSpelling = true, SetLastError = true,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int LinkStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out StatData data);

    [DllImport("libc", EntryPoint = "fstatat", ExactSpelling = true, SetLastError = true,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int RelativeStat(SafeFileHandle parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out StatData data, int flags);

    [DllImport("libc", EntryPoint = "geteuid", ExactSpelling = true)]
    private static extern uint EffectiveUid();

    internal static uint CurrentUid => EffectiveUid();

    internal static StatData LStat(string path) => LinkStat(path, out var data) == 0
        ? data : throw new IOException("Cannot inspect the update path.", Marshal.GetLastPInvokeError());

    internal static StatData Stat(SafeFileHandle handle) => FileStat(handle, out var data) == 0
        ? data : throw new IOException("Cannot inspect the update file.", Marshal.GetLastPInvokeError());

    internal static StatData At(SafeFileHandle parent, string path) => RelativeStat(parent, path, out var data, NoLinks) == 0
        ? data : throw new IOException("Cannot inspect the update item.", Marshal.GetLastPInvokeError());

    internal static void RequireSingleFile(SafeFileHandle handle)
    {
        var data = Stat(handle);
        if ((data.Mode & 0xf000) != 0x8000 || data.Links != 1)
            throw new IOException("Expected a regular update file with a single link.");
    }
}

// Hold both directories open throughout handoff. Only exchange whole bundles
// on the same volume. In particular, never modify the running Mach-O in place.
internal sealed class BundleSwap : IBundleSwap
{
    private const string Name = "StellaTide.app";
    private const ushort Private = 0x1c0; // 0700
    private const int DirectoryFlags = 0x00100000 | 0x01000000 | 0x20000000; // O_DIRECTORY | O_CLOEXEC | O_NOFOLLOW_ANY
    private const uint SwapFlags = 0x2 | 0x10; // RENAME_SWAP | RENAME_NOFOLLOW_ANY
    private readonly string _parent;
    private readonly string _leaf = $".stellatide-update-{Guid.NewGuid():N}";
    private readonly SafeFileHandle _parentHandle;
    private readonly SafeFileHandle _workHandle;
    private readonly Bundle _original;
    private Bundle _candidate;
    private enum Phase { Staging, Swapped, RolledBack, Completed, Disposed }
    private Phase _phase;

    public string StagedApp { get; }
    public bool RecoveryRequired { get; private set; }

    [DllImport("libc", EntryPoint = "faccessat", ExactSpelling = true, SetLastError = true,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int CheckAccess(SafeFileHandle parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int mode, int flags);

    [DllImport("libc", EntryPoint = "mkdirat", ExactSpelling = true, SetLastError = true,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int MakeDirectory(SafeFileHandle parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        ushort mode);

    [DllImport("libc", EntryPoint = "unlinkat", ExactSpelling = true, SetLastError = true,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Unlink(SafeFileHandle parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "renameatx_np", ExactSpelling = true, SetLastError = true,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Rename(SafeFileHandle from, [MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        SafeFileHandle to, [MarshalAs(UnmanagedType.LPUTF8Str)] string target, uint flags);

    private static string ParentDirectory(string installedApp)
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(15) || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new PlatformNotSupportedException();
        if (!Path.IsPathFullyQualified(installedApp) || Path.GetFullPath(installedApp) != installedApp ||
            Path.GetFileName(installedApp) != Name)
            throw new IOException("Invalid installation location.");
        return Path.GetDirectoryName(installedApp)!;
    }

    // Advisory only. Don't create a staging folder before the user requests
    // installation. The actual exchange reopens and checks both directories.
    internal static void CheckLocation(string installedApp)
    {
        using var parent = OpenDirectory(ParentDirectory(installedApp));
        const int writeAndSearch = 2 | 1; // W_OK | X_OK
        if (Inspect(parent).Device != DarwinFile.Stat(parent).Device ||
            CheckAccess(parent, ".", writeAndSearch, 0) != 0)
            throw new IOException("Unsupported update directory.");
    }

    internal BundleSwap(string installedApp)
    {
        _parent = ParentDirectory(installedApp);
        var work = Path.Combine(_parent, _leaf);
        StagedApp = Path.Combine(work, Name);
        _parentHandle = OpenDirectory(_parent);
        try
        {
            _original = Inspect(_parentHandle);
            if (MakeDirectory(_parentHandle, _leaf, Private) != 0)
                throw new IOException("Cannot create private update directory.", Marshal.GetLastPInvokeError());
            _workHandle = OpenDirectory(work);
            CheckDirectories();
        }
        catch
        {
            _workHandle?.Dispose();
            _parentHandle.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenDirectory(string path)
    {
        int fd = DarwinFile.Open(path, DirectoryFlags);
        return fd >= 0 ? new SafeFileHandle(fd, ownsHandle: true) :
            throw new IOException("Cannot open update directory.", Marshal.GetLastPInvokeError());
    }

    private readonly record struct Bundle(int Device, ulong Directory, ulong Executable);

    private static Bundle Inspect(SafeFileHandle parent)
    {
        var root = DarwinFile.At(parent, Name);
        var executable = DarwinFile.At(parent, Name + "/" + MacBundleVerifier.Executable);
        if ((root.Mode & 0xf000) != 0x4000 || root.Device != executable.Device || root.Uid != DarwinFile.CurrentUid ||
            executable.Uid != root.Uid || (executable.Mode & 0xf000) != 0x8000 || executable.Links != 1)
            throw new IOException("Invalid update bundle.");
        return new(root.Device, root.Inode, executable.Inode);
    }

    private void CheckDirectories()
    {
        using var parent = OpenDirectory(_parent);
        var location = DarwinFile.Stat(parent);
        var stage = DarwinFile.At(_parentHandle, _leaf);
        if (!SameDirectory(location, DarwinFile.Stat(_parentHandle)) || !SameDirectory(stage, DarwinFile.Stat(_workHandle)) ||
            location.Device != _original.Device || stage.Device != location.Device ||
            stage.Uid != DarwinFile.CurrentUid || (stage.Mode & 0xfff) != Private)
            throw new IOException("Update directory changed.");
    }

    private static bool SameDirectory(DarwinFile.StatData a, DarwinFile.StatData b) =>
        a.Device == b.Device && a.Inode == b.Inode;

    private void Verify(Bundle installed, Bundle staged)
    {
        CheckDirectories();
        if (Inspect(_parentHandle) != installed || Inspect(_workHandle) != staged)
            throw new IOException("Update bundle identity changed.");
    }

    private void Exchange()
    {
        if (Rename(_parentHandle, Name, _workHandle, Name, SwapFlags) != 0)
            throw new IOException("Cannot exchange update bundles.", Marshal.GetLastPInvokeError());
    }

    public void Swap()
    {
        if (_phase != Phase.Staging) throw new InvalidOperationException();
        _candidate = Inspect(_workHandle);
        if (_candidate.Device != _original.Device || _candidate == _original)
            throw new IOException("Invalid update location.");
        Verify(_original, _candidate);
        Exchange();
        _phase = Phase.Swapped;
        RecoveryRequired = true;
        try
        {
            Verify(_candidate, _original);
        }
        catch
        {
            // A transient lookup failure can clear. Rollback requires fresh proof
            // of both identities. Otherwise retain the backup for manual recovery.
            Rollback();
            throw;
        }
    }

    internal void VerifyForHandoff()
    {
        if (_phase != Phase.Swapped) throw new InvalidOperationException();
        Verify(_candidate, _original);
    }

    public void Rollback()
    {
        VerifyForHandoff();
        Exchange();
        Verify(_original, _candidate);
        RecoveryRequired = false;
        _phase = Phase.RolledBack;
    }

    public void Complete()
    {
        VerifyForHandoff();
        RecoveryRequired = false;
        _phase = Phase.Completed;
    }

    private static void Remove(SafeFileHandle parent, string path, bool directory)
    {
        int flags = DarwinFile.NoLinks | (directory ? 0x80 : 0); // AT_REMOVEDIR
        if (Unlink(parent, path, flags) != 0 && Marshal.GetLastPInvokeError() != 2) // ENOENT
            throw new IOException("Cannot retire staged item.");
    }

    public void Dispose()
    {
        if (_phase == Phase.Disposed) return;
        try
        {
            if (RecoveryRequired) return;
            if (_phase == Phase.Completed) Verify(_candidate, _original);
            else if (_phase == Phase.RolledBack) Verify(_original, _candidate);
            else
            {
                CheckDirectories();
                if (Inspect(_parentHandle) != _original) return;
                if (_candidate != default && Inspect(_workHandle) != _candidate) return;
            }

            // Never recursively delete a path. Only our fixed package entries and
            // empty directories are eligible, including after partial extraction.
            foreach (var file in MacBundleVerifier.Files)
                Remove(_workHandle, Name + "/" + file, directory: false);
            foreach (var folder in MacBundleVerifier.Files.Select(Path.GetDirectoryName).OrderByDescending(s => s!.Length))
                Remove(_workHandle, Name + "/" + folder, directory: true);
            Remove(_workHandle, Name, directory: true);
            Remove(_parentHandle, _leaf, directory: true);
        }
        catch (Exception)
        {
            // A changed directory or a busy file must not turn a successful handoff into a failure.
        }
        finally
        {
            _phase = Phase.Disposed;
            _workHandle.Dispose();
            _parentHandle.Dispose();
        }
    }
}
