using System.IO;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Settings;

// Only opt-in fingerprints are persisted. An unknown or unreadable account defaults to off.
internal sealed class AutoResetPreferenceStore(string? path = null) : IAutoResetPreferenceStore
{
    private readonly string _path = Path.GetFullPath(
        path ?? Path.Combine(AppPaths.LocalDataDirectory, "auto-reset-accounts.txt"));

    public bool IsEnabled(string accountKey)
    {
        try
        {
            return Load().Contains(accountKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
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
            File.WriteAllLines(temporary, accounts);
            File.Move(temporary, _path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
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

    private HashSet<string> Load()
    {
        if (!File.Exists(_path))
        {
            return [];
        }

        var accounts = File.ReadAllLines(_path);
        return accounts.All(IsFingerprint) ? new(accounts, StringComparer.Ordinal) : [];
    }

    private static bool IsFingerprint(string key) => key.Length == 64 && key.All(char.IsAsciiHexDigitUpper);
}
