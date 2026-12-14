using System.IO;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Settings;

// Only opt-in fingerprints are persisted. An unknown or unreadable account defaults to off.
internal sealed class AutoResetPreferenceStore(string? path = null) : IAutoResetPreferenceStore
{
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

        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var accounts = Load();
            if (enabled)
            {
                accounts.Add(accountKey);
            }
            else
            {
                accounts.Remove(accountKey);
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
            if (!enabled && File.Exists(BlockPath(accountKey)))
            {
                File.Delete(BlockPath(accountKey));
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!enabled)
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
