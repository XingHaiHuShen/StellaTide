using System.IO;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Settings;

// Only opt-in fingerprints are persisted. An unknown or unreadable account defaults to off.
internal sealed class AutoResetPreferenceStore(string? path = null) : IAutoResetPreferenceStore
{
    // Source changes and the current worker may use separate store instances.
    // A pending read-modify-write must not restore accounts after a clear.
    private static readonly Lock WriteGate = new();
    private readonly string _path = Path.GetFullPath(
        path ?? Path.Combine(AppPaths.LocalDataDirectory, "auto-reset-accounts.txt"));

    public bool? IsEnabled(string accountKey)
    {
        if (!IsFingerprint(accountKey) || File.Exists(BlockPath(accountKey)))
        {
            return false;
        }
        try
        {
            return Load().Contains(accountKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool TrySetEnabled(string accountKey, bool enabled)
    {
        if (!IsFingerprint(accountKey))
        {
            return false;
        }
        lock (WriteGate) return TryWrite(accountKey, enabled);
    }

    internal bool TryClearGrants()
    {
        lock (WriteGate) return TryWrite(null, false);
    }

    private bool TryWrite(string? accountKey, bool enabled)
    {
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // Replace the whole list, including accounts never seen in this run.
            var accounts = accountKey is null ? [] : Load();
            if (accountKey is not null)
            {
                if (enabled) accounts.Add(accountKey);
                else accounts.Remove(accountKey);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var writer = new StreamWriter(stream, leaveOpen: true);
                foreach (var account in accounts)
                {
                    writer.WriteLine(account);
                }
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
            // A prior failed disarm must not be cleared until the old grant is gone.
            if (accountKey is not null && !enabled && File.Exists(BlockPath(accountKey)))
            {
                File.Delete(BlockPath(accountKey));
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (accountKey is not null && !enabled)
            {
                // A read lock can prevent replacing the preference file while
                // its directory is still writable. Veto this account alone.
                try
                {
                    using var marker = File.Open(BlockPath(accountKey), FileMode.OpenOrCreate, FileAccess.Write);
                    marker.Flush(flushToDisk: true);
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    // The service stays disarmed and retries on refresh and exit.
                }
            }
            return false;
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private string BlockPath(string accountKey) => $"{_path}.{accountKey}.off";

    private HashSet<string> Load()
    {
        try
        {
            var accounts = File.ReadAllLines(_path);
            return accounts.All(IsFingerprint) ? new(accounts, StringComparer.Ordinal) : [];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
    }

    private static bool IsFingerprint(string key) => key.Length == 64 && key.All(char.IsAsciiHexDigitUpper);
}
