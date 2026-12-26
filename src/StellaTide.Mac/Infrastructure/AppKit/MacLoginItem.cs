using System.Runtime.InteropServices;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Infrastructure.AppKit;

internal enum MacLoginStatus { Unavailable, NotRegistered, Enabled, RequiresApproval, NotFound }
internal enum MacLoginIssue { None, Location, Translocated, ChangeFailed }

internal readonly record struct MacLoginState(MacLoginStatus Status, MacLoginIssue Issue = MacLoginIssue.None)
{
    internal bool CanEnable => Status is MacLoginStatus.NotRegistered or MacLoginStatus.NotFound &&
        Issue is MacLoginIssue.None or MacLoginIssue.ChangeFailed;

    // A revoked or pending registration can still be removed, even after a move.
    internal bool CanDisable => Status is MacLoginStatus.Enabled or MacLoginStatus.RequiresApproval;
}

// Called on AppKit's main thread. System Settings owns both registration and consent.
internal sealed class MacLoginItem(Func<nint> readStatus, Action<bool> change, Action openSettings,
    Func<MacLoginIssue> location)
{
    internal MacLoginItem() : this(ServiceManagement.Read, ServiceManagement.Change, ServiceManagement.OpenSettings,
        () => CheckLocation(Environment.ProcessPath, File.Exists)) { }

    internal MacLoginState Read()
    {
        MacLoginStatus status;
        try
        {
            // SMAppServiceStatus is an NSInteger. An unknown value must not look like Off.
            status = readStatus() switch
            {
                0 => MacLoginStatus.NotRegistered,
                1 => MacLoginStatus.Enabled,
                2 => MacLoginStatus.RequiresApproval,
                3 => MacLoginStatus.NotFound,
                _ => MacLoginStatus.Unavailable
            };
        }
        catch (Exception error) when (Unavailable(error)) { return default; }

        if (status == MacLoginStatus.Unavailable) return default;
        // Losing access to the installed bundle must not hide a registration.
        try { return new(status, location()); }
        catch (Exception error) when (Unavailable(error)) { return new(status, MacLoginIssue.Location); }
    }

    internal MacLoginState SetEnabled(bool enabled)
    {
        // Recheck on the click. A system change since the panel opened may have
        // satisfied the request or withdrawn permission to start at login.
        var before = Read();
        if (enabled ? !before.CanEnable : !before.CanDisable) return before;
        try { change(enabled); }
        catch (Exception error) when (Unavailable(error)) { }

        // Even a rejected registration can leave a pending approval. Never
        // persist the requested value or re-register on the user's behalf.
        var after = Read();
        var applied = enabled ? after.Status is MacLoginStatus.Enabled or MacLoginStatus.RequiresApproval
            : after.Status == MacLoginStatus.NotRegistered;
        return applied || after.Status == MacLoginStatus.Unavailable || after.Issue != MacLoginIssue.None
            ? after : after with { Issue = MacLoginIssue.ChangeFailed };
    }

    internal bool OpenSettings()
    {
        try
        {
            openSettings();
            return true;
        }
        catch (Exception error) when (Unavailable(error)) { return false; }
    }

    internal static MacLoginIssue CheckLocation(string? executable, Func<string, bool> exists) =>
        MacBundleVerifier.CheckLocation(executable) switch
        {
            InstallIssue.Translocated => MacLoginIssue.Translocated,
            InstallIssue.None when exists(executable!) => MacLoginIssue.None,
            _ => MacLoginIssue.Location
        };

    private static bool Unavailable(Exception error) =>
        error is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException
            or IOException or UnauthorizedAccessException;

    private static class ServiceManagement
    {
        private const string Framework = "/System/Library/Frameworks/ServiceManagement.framework/ServiceManagement";
        private static readonly nint Library = OperatingSystem.IsMacOSVersionAtLeast(15) &&
            NativeLibrary.TryLoad(Framework, out var library) ? library : 0;

        private static nint Service => Library != 0 ? Class("SMAppService") : throw new InvalidOperationException();
        private static nint MainApp => Get(Service, "mainAppService") is var app && app != 0
            ? app : throw new InvalidOperationException();

        internal static nint Read() => Get(MainApp, "status");

        // Pass a null NSError**. The subsequent status read determines the
        // outcome without passing native errors or local paths to the UI.
        internal static void Change(bool enabled) =>
            _ = Flag(MainApp, enabled ? "registerAndReturnError:" : "unregisterAndReturnError:", 0);

        internal static void OpenSettings() => Send(Service, "openSystemSettingsLoginItems");
    }
}
