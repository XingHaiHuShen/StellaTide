using StellaTide.Application;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Settings;
using StellaTide.MacCheck;

namespace StellaTide.Mac.Infrastructure;

// A CLI choice owns its trust result, live data and title reader together.
// Never reuse any of them when the user switches executables.
internal sealed record MacActivityRuntime(
    IActivityHookSetupService Hooks, ICodexAppServerSession Session,
    Func<Action<ActivityHookSetupStatus>, CodexActivityMonitor> CreateMonitor) : IAsyncDisposable
{
    internal static MacActivityRuntime Create(string? cli)
    {
        var paths = MacActivityPaths.Current();
        var executable = MacActivityPaths.InstalledExecutable();
        var session = MacActivityConnection.ForQuota(cli, CliLocator.Find, CodexProbe.StartInfo);
        return Create(paths, executable, session);
    }

    internal static MacActivityRuntime Create(MacActivityPaths paths, string executable, ICodexAppServerSession session)
    {
        var hooks = new MacActivityHooks(paths.CodexHome, executable, session);
        return new(hooks, session, onAccessLost =>
        {
            MacActivitySignals.EnsurePrivateDirectory(paths.Directory);
            var recovery = new LocalActivityRecovery(paths.CodexHome, hooks, onAccessLost, MacActivityFiles.OpenRollout);
            return new(new MacActivitySignals(paths.Directory), new CodexTurnCompletionReader(session),
                readLocalEvents: recovery.ReadAsync, readStateReader: new CodexReadStateReader(session),
                reminderStore: new ActivityReminderStore(Path.Combine(paths.Directory, "activity-reminders.json"),
                    MacActivityFiles.OpenReminder));
        });
    }

    public ValueTask DisposeAsync() => Session.DisposeAsync();
}
