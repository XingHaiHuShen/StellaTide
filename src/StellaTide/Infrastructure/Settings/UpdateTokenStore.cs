using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Windows;

namespace StellaTide.Infrastructure.Settings;

// A one-byte channel preference and the DPAPI ciphertext are replaced together.
// Selecting anonymous access never needs to decrypt the saved token.
internal sealed class UpdateTokenStore(string? path = null) : IUpdateTokenStore
{
    private const byte Anonymous = 0;
    private const byte Personal = 1;
    private const int MaximumTokenBytes = 4096;
    private const int MaximumFileBytes = 16 * 1024;
    private static ReadOnlySpan<byte> Purpose => "StellaTide.GitHubUpdateToken.v1"u8;
    private readonly string _path = Path.GetFullPath(path ?? Path.Combine(AppPaths.LocalDataDirectory, "update-token.bin"));

    public bool HasToken
    {
        get
        {
            try { return Exists(); }
            catch (Exception ex) when (IsStorageError(ex)) { return false; }
        }
    }

    public bool UsePersonal
    {
        get
        {
            if (!HasToken) return false;
            try
            {
                using var stream = File.OpenRead(_path);
                return stream.ReadByte() != Anonymous;
            }
            catch (Exception ex) when (IsStorageError(ex))
            {
                // Preserve the unavailable-credential warning for an unreadable file.
                return true;
            }
        }
    }

    public string? ReadToken()
    {
        try
        {
            var record = ReadRecord();
            if (record is not { Length: > 1 } || record[0] != Personal) return null;
            var bytes = ProtectedData.Unprotect(record.AsSpan(1), DataProtectionScope.CurrentUser, Purpose);
            try
            {
                return bytes.Length is > 0 and <= MaximumTokenBytes &&
                    !bytes.AsSpan().ContainsAnyExceptInRange((byte)'!', (byte)'~')
                    ? Encoding.ASCII.GetString(bytes) : null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            return null;
        }
    }

    public bool TrySave(string token)
    {
        if (token is not { Length: > 0 and <= MaximumTokenBytes } ||
            token.AsSpan().ContainsAnyExceptInRange('!', '~')) return false;

        var bytes = Encoding.ASCII.GetBytes(token);
        try
        {
            var encrypted = ProtectedData.Protect(bytes, DataProtectionScope.CurrentUser, Purpose);
            Write(Personal, encrypted);
            return true;
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public bool TrySelect(bool personal)
    {
        try
        {
            var record = ReadRecord();
            if (record is null) return !personal;
            var channel = personal ? Personal : Anonymous;
            if (record.Length == 0 || record[0] != channel)
            {
                Write(channel, record.AsSpan(Math.Min(1, record.Length)));
            }
            return true;
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            return false;
        }
    }

    public bool TryRemove()
    {
        try
        {
            if (Exists()) File.Delete(_path);
            return true;
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            return false;
        }
    }

    private bool Exists()
    {
        try
        {
            WindowsUpdateFiles.RequireDirectory(Path.GetDirectoryName(_path)!);
            return WindowsUpdateFiles.RequireFile(_path, optional: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private byte[]? ReadRecord()
    {
        if (!Exists()) return null;
        using var stream = File.OpenRead(_path);
        if (stream.Length > MaximumFileBytes) throw new IOException("Oversized update credential file.");
        var record = new byte[(int)stream.Length];
        stream.ReadExactly(record);
        return record;
    }

    private void Write(byte channel, ReadOnlySpan<byte> encrypted)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        WindowsUpdateFiles.RequireDirectory(directory);
        WindowsUpdateFiles.RequireFile(_path, optional: true);
        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                stream.WriteByte(channel);
                stream.Write(encrypted);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    private static bool IsStorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException or CryptographicException;
}
