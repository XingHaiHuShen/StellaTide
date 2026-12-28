using System.Security;
using System.Text.Json;
using StellaTide.Application;

namespace StellaTide.Mac.Infrastructure;

// AutoResetService removes a grant before using it and restores it only on
// clean shutdown. A separate veto survives a failure to replace the grant file.
internal sealed class MacAutoResetPreferences(MacResetFiles files) : IAutoResetPreferenceStore
{
    private readonly Lock _gate = new();

    // A Finder upgrade can leave only the old app's clean-exit grants.
    // Inspect an existing private store without activating or changing a grant.
    internal static bool HasLegacyGrant(string? directory = null)
    {
        using var files = MacResetFiles.TryOpen(directory, create: false);
        if (files is null) return false;
        var preferences = new MacAutoResetPreferences(files);
        try
        {
            var revoked = preferences.Read(revoked: true);
            return preferences.Read(revoked: false).Any(account => !revoked.Contains(account));
        }
        catch (Exception error) when (StorageFailure(error))
        {
            return false;
        }
    }

    public bool? IsEnabled(string accountKey)
    {
        if (!IsFingerprint(accountKey)) return false;
        lock (_gate)
        {
            try
            {
                return !Read(revoked: true).Contains(accountKey) && Read(revoked: false).Contains(accountKey);
            }
            catch (Exception error) when (StorageFailure(error))
            {
                return null;
            }
        }
    }

    public bool TrySetEnabled(string accountKey, bool enabled)
    {
        if (!IsFingerprint(accountKey)) return false;
        lock (_gate)
        {
            try
            {
                var revoked = Read(revoked: true);
                if (enabled && revoked.Contains(accountKey)) return false;
                var grants = Read(revoked: false);
                if (enabled) grants.Add(accountKey);
                else grants.Remove(accountKey);
                files.WriteAccounts(revoked: false, JsonSerializer.Serialize(grants));
                // Clear a previous veto only once the old grant is gone.
                if (!enabled && revoked.Remove(accountKey))
                    files.WriteAccounts(revoked: true, JsonSerializer.Serialize(revoked));
                return true;
            }
            catch (Exception error) when (StorageFailure(error))
            {
                if (!enabled) Veto(accountKey);
                return false;
            }
        }
    }

    private void Veto(string accountKey)
    {
        try
        {
            var revoked = Read(revoked: true);
            if (revoked.Add(accountKey)) files.WriteAccounts(revoked: true, JsonSerializer.Serialize(revoked));
        }
        catch (Exception error) when (StorageFailure(error))
        {
            // An unwritable directory leaves this account paused. The service
            // retries disarming on refresh and shutdown.
        }
    }

    private HashSet<string> Read(bool revoked)
    {
        if (files.ReadAccounts(revoked) is not { } json) return [];
        var accounts = JsonSerializer.Deserialize<HashSet<string>>(json);
        if (accounts is null || !accounts.All(IsFingerprint)) throw new InvalidDataException();
        return accounts;
    }

    private static bool IsFingerprint(string? key) => key is { Length: 64 } && key.All(char.IsAsciiHexDigitUpper);

    private static bool StorageFailure(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException or
            JsonException or ObjectDisposedException;
}
