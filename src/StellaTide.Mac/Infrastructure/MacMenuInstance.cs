using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Infrastructure;

internal static class MacMenuInstance
{
    internal static Mutex? TryOpen(Guid? relaunch) =>
        TryOpen(relaunch, "StellaTide.Menu", OtherMenuRunning);

    internal static Mutex? TryOpen(Guid? relaunch, string name, Func<bool> otherMenuRunning)
    {
        // Keep the name alive across the handoff, including the interval in which
        // both processes exist. A handle never authorizes a candidate to start
        // monitoring. Only MacRelaunch's acknowledgment can do that.
        Mutex? lease = new(false, name,
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false }, out bool created);
        try
        {
            if (relaunch is null && (!created || otherMenuRunning())) return null;
            var result = lease;
            lease = null;
            return result;
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private static bool OtherMenuRunning()
    {
        // Older builds have no lease. Match the bundle even when macOS moved
        // the new copy into AppTranslocation or dropped its launch argument.
        var identifier = Get(Get(Class("NSBundle"), "mainBundle"), "bundleIdentifier");
        if (identifier == 0) return false;
        var running = Class("NSRunningApplication");
        var current = Get(running, "currentApplication");
        var apps = Get(running, "runningApplicationsWithBundleIdentifier:", identifier);
        var count = Get(apps, "count");
        for (nint i = 0; i < count; i++)
        {
            var app = Get(apps, "objectAtIndex:", i);
            // Concurrent ordinary launches race for the lease before finishing
            // AppKit startup. Do not reject the winner because of a pending copy.
            if (!Flag(app, "isEqual:", current) &&
                Flag(app, "isFinishedLaunching") && !Flag(app, "isTerminated")) return true;
        }
        return false;
    }
}
