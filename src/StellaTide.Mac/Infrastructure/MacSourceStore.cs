using System.Security;
using StellaTide.Application;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Infrastructure;

// NSUserDefaults is shared by the current menu and a hidden update candidate.
// Consult it only after the single-instance / update handshake has completed.
internal static class MacSourceStore
{
    private const string Sources = "QuotaSources";
    private const string RequireRevocation = "CodexResetReauthorizationRequired";
    internal const string ActivityKey = "MonitorCodexSessions";
    internal const string IconOnly = "MenuIconOnly";
    private static nint Defaults => Get(Class("NSUserDefaults"), "standardUserDefaults");

    // A normal defaults lookup also searches launch arguments, global settings
    // and registered defaults. None of those establishes a previous opt-in.
    private static nint ApplicationDomain()
    {
        var name = Get(Get(Class("NSBundle"), "mainBundle"), "bundleIdentifier");
        if (name == 0) name = Get(Get(Class("NSProcessInfo"), "processInfo"), "processName");
        return Get(Defaults, "persistentDomainForName:", name);
    }

    private static nint Stored(string key) => Get(ApplicationDomain(), "objectForKey:", Str(key));

    internal static bool MonitorSessions()
    {
        var value = Stored(ActivityKey);
        return Flag(value, "isKindOfClass:", Class("NSNumber")) && Get(value, "integerValue") == 1;
    }

    internal static (SourcePreferences Preferences, bool Invalid) Load(bool upgraded)
    {
        var domain = ApplicationDomain();
        var value = Get(domain, "objectForKey:", Str(Sources));
        string? json = null;
        if (value != 0)
        {
            // Reject wrong types and embedded NULs before decoding the JSON.
            if (!Flag(value, "isKindOfClass:", Class("NSString")) || Get(value, "length") > 65536 ||
                Managed(value) is not { } text || text.Length != Get(value, "length"))
                return (SourcePreferences.NewInstall, true);
            json = text;
        }
        nint Item(string key) => Get(domain, "objectForKey:", Str(key));
        return Resolve(json, upgraded, key => Item(key) != 0, initial => Save(initial, revoke: false),
            () => MacAutoResetPreferences.HasLegacyGrant(),
            key => Flag(Item(key), "isKindOfClass:", Class("NSNumber")));
    }

    // Zero is a valid choice for every legacy integer preference.
    private static readonly string[] LegacyKeys = ["DisabledPlugins", ActivityKey,
        "DisableUpdateCheckOnLaunch", "GitHubUpdateChannel", "MenuDisplayMode", "PanelTheme",
        "InterfaceLanguage", "TimeFormat"];

    internal static (SourcePreferences Preferences, bool Invalid) Resolve(string? json, bool upgraded,
        Func<string, bool> hasKey, Func<SourcePreferences, bool>? saveInitial = null,
        Func<bool>? hasLegacyGrant = null, Func<string, bool>? isLegacyNumber = null)
    {
        if (json != null)
            return SourcePreferences.TryParse(json, out var stored) ? (stored, false) : (SourcePreferences.NewInstall, true);

        if (hasKey(RequireRevocation)) return (SourcePreferences.NewInstall, true);
        bool hasLegacyPreference = false;
        foreach (var key in LegacyKeys)
        {
            if (!hasKey(key)) continue;
            if (isLegacyNumber?.Invoke(key) == false) return (SourcePreferences.NewInstall, true);
            hasLegacyPreference = true;
        }
        if (hasLegacyPreference) return (SourcePreferences.Legacy, false);
        // Record the first launch before any appearance or update choice can
        // look like a legacy installation. A handoff or a clean-exit grant
        // may be the only evidence of an upgrade with otherwise default settings.
        bool legacy = upgraded || !hasKey(IconOnly) && hasLegacyGrant?.Invoke() == true;
        var initial = legacy ? SourcePreferences.Legacy : SourcePreferences.NewInstall;
        return saveInitial?.Invoke(initial) == false ? (SourcePreferences.NewInstall, true) : (initial, false);
    }

    internal static bool Save(SourcePreferences preferences, bool revoke)
    {
        // Save the veto before changing source ownership. A crash during
        // shutdown must never re-arm grants belonging to another account.
        if (revoke)
        {
            Send(Defaults, "setInteger:forKey:", 1, Str(RequireRevocation));
            if (!Flag(Defaults, "synchronize") || Stored(RequireRevocation) == 0) return false;
        }
        var json = preferences.Serialize();
        Send(Defaults, "setObject:forKey:", Str(json), Str(Sources));
        return Flag(Defaults, "synchronize") && Flag(Stored(Sources), "isEqual:", Str(json));
    }

    internal static bool PrepareResets(MacResetFiles files)
    {
        // A rollback can reacquire the reset lease on a worker thread.
        var pool = New("NSAutoreleasePool");
        try
        {
            if (Stored(RequireRevocation) == 0) return true;
            if (!ClearGrants(files)) return false;
            Send(Defaults, "removeObjectForKey:", Str(RequireRevocation));
            return Flag(Defaults, "synchronize") && Stored(RequireRevocation) == 0;
        }
        finally { Send(pool, "drain"); }
    }

    internal static bool ClearGrants(MacResetFiles files)
    {
        try
        {
            // Leave the independent idempotency journal and per-account vetoes intact.
            files.WriteAccounts(revoked: false, "[]");
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }
}
