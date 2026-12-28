using System.Security;
using System.Security.Cryptography;
using System.Text;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Infrastructure;

// Keep ownership separate from the optional activity listener. Two app bundles
// can coexist during an update, but only one may read or change reset state.
internal sealed class MacResetFiles : IDisposable
{
    private const string Attempts = "pending-rate-limit-reset.json";
    private const string Grants = "auto-reset-accounts.json";
    private const string Revocations = "auto-reset-revoked.json";
    private const int MaximumBytes = 1024 * 1024;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Lock _gate = new();
    private readonly string _directory;
    private readonly (int Device, ulong Inode) _identity;
    private Mutex? _lease;

    private MacResetFiles(string directory, Mutex lease, bool create)
    {
        _directory = directory;
        _lease = lease;
        if (create)
        {
            MacActivityDirectory.CheckPath(directory);
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, PrivateDirectory);
        }
        _identity = CheckDirectory();
        OpenExisting(Path.Combine(_directory, Attempts))?.Dispose();
    }

    internal static MacResetFiles? TryOpen(string? directory = null, bool create = true)
    {
        Mutex? lease = null;
        try
        {
            var name = "StellaTide.Resets";
            if (directory is null)
            {
                if (!OperatingSystem.IsMacOS()) return null;
                directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Library", "Application Support", "StellaTide", "Resets");
            }
            else
            {
                // Isolate synthetic directories from the real user's lease.
                directory = Path.TrimEndingDirectorySeparator(directory);
                name += "." + Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(directory.ToUpperInvariant())));
            }
            if (!create && !Directory.Exists(directory)) return null;
            // The handle's lifetime is the lease. No thread owns a mutex across awaits.
            lease = new Mutex(false, name,
                new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false }, out bool created);
            if (!created) return null;
            var files = new MacResetFiles(directory, lease, create);
            lease = null;
            return files;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or
            ArgumentException or NotSupportedException or WaitHandleCannotBeOpenedException)
        {
            return null;
        }
        finally
        {
            lease?.Dispose();
        }
    }

    internal string? ReadAttempts() => Read(Attempts);
    internal void WriteAttempts(string json) => Write(Attempts, json);
    internal string? ReadAccounts(bool revoked) => Read(revoked ? Revocations : Grants);
    internal void WriteAccounts(bool revoked, string json) => Write(revoked ? Revocations : Grants, json);

    private (int Device, ulong Inode) CheckDirectory()
    {
        MacActivityDirectory.CheckPath(_directory);
        if (!Directory.Exists(_directory) ||
            !OperatingSystem.IsWindows() && File.GetUnixFileMode(_directory) != PrivateDirectory)
            throw new IOException("Expected a private reset directory.");
        if (!OperatingSystem.IsMacOS()) return default;
        var info = DarwinFile.LStat(_directory);
        if (info.Uid != DarwinFile.CurrentUid || (info.Mode & 0xf000) != 0x4000)
            throw new IOException("Unexpected reset directory owner or type.");
        return (info.Device, info.Inode);
    }

    private void VerifyAccess()
    {
        ObjectDisposedException.ThrowIf(_lease is null, this);
        if (CheckDirectory() != _identity) throw new IOException("The reset directory changed.");
    }

    private static FileStream? OpenExisting(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            !OperatingSystem.IsWindows() && File.GetUnixFileMode(path) != PrivateFile)
            throw new IOException("Expected a private reset file.");
        // The reminder reader checks the opened Darwin handle for type, owner,
        // link count and 0600 permissions without following links or blocking on FIFOs.
        return MacActivityFiles.OpenReminder(path);
    }

    private string? Read(string name)
    {
        lock (_gate)
        {
            VerifyAccess();
            using var file = OpenExisting(Path.Combine(_directory, name));
            if (file is null) return null;
            var length = file.Length;
            if (length > MaximumBytes) throw new InvalidDataException("Reset state exceeds the size limit.");
            var bytes = new byte[length];
            file.ReadExactly(bytes);
            if (file.ReadByte() != -1) throw new IOException("Reset state changed during read.");
            try { return Utf8.GetString(bytes); }
            catch (DecoderFallbackException) { throw new InvalidDataException("Invalid reset state encoding."); }
        }
    }

    private void Write(string name, string content)
    {
        lock (_gate)
        {
            VerifyAccess();
            if (Utf8.GetByteCount(content) > MaximumBytes)
                throw new InvalidDataException("Reset state exceeds the size limit.");
            var path = Path.Combine(_directory, name);
            var temporary = Path.Combine(_directory, $".reset-{Guid.NewGuid():N}.tmp");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
            var output = new FileStream(temporary, options);
            DarwinFile.StatData staged = default;
            try
            {
                using (output)
                {
                    VerifyAccess();
                    if (OperatingSystem.IsMacOS())
                    {
                        staged = DarwinFile.Stat(output.SafeFileHandle);
                        if (!MacActivityFiles.IsRegularUserFile(staged) || (staged.Mode & 0xfff) != (int)PrivateFile)
                            throw new IOException("Unsafe staging file.");
                    }
                    output.Write(Utf8.GetBytes(content));
                    output.Flush(flushToDisk: true);
                }
                bool replace;
                using (var existing = OpenExisting(path)) replace = existing is not null;
                CheckStaging();
                File.Move(temporary, path, overwrite: replace);
            }
            catch
            {
                CheckStaging();
                File.Delete(temporary);
                throw;
            }

            void CheckStaging()
            {
                VerifyAccess();
                if (!OperatingSystem.IsMacOS()) return;
                var info = DarwinFile.LStat(temporary);
                if (info.Device != staged.Device || info.Inode != staged.Inode ||
                    !MacActivityFiles.IsRegularUserFile(info) || (info.Mode & 0xfff) != (int)PrivateFile)
                    throw new IOException("Staged reset state changed.");
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _lease?.Dispose();
            _lease = null;
        }
    }
}
