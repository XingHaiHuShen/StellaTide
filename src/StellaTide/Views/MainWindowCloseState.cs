using StellaTide.Application.Updates;

namespace StellaTide.Views;

public enum MainWindowCloseAction
{
    MinimizeToTaskbar,
    CloseAndShutdownApplication,
    CloseForSessionEnding,
    RestartApplication
}

public sealed class MainWindowCloseState
{
    private MainWindowCloseAction _action = MainWindowCloseAction.MinimizeToTaskbar;

    public MainWindowCloseAction GetCloseAction() => _action;

    public void RequestExplicitExit()
    {
        if (_action == MainWindowCloseAction.MinimizeToTaskbar)
        {
            _action = MainWindowCloseAction.CloseAndShutdownApplication;
        }
    }

    internal bool CanRestart(UpdatePhase phase) =>
        _action == MainWindowCloseAction.MinimizeToTaskbar && !InstallerOwnsRestart(phase);

    internal bool TryRequestRestart(UpdatePhase phase)
    {
        if (!CanRestart(phase))
        {
            return false;
        }
        _action = MainWindowCloseAction.RestartApplication;
        return true;
    }

    // An update handoff can finish while shutdown drains the installer.
    internal bool ShouldRestart(int exitCode, UpdatePhase phase) =>
        exitCode == 0 && _action == MainWindowCloseAction.RestartApplication && !InstallerOwnsRestart(phase);

    private static bool InstallerOwnsRestart(UpdatePhase phase) =>
        phase is UpdatePhase.Installing or UpdatePhase.Restarting;

    public void NotifySessionEnding() =>
        _action = MainWindowCloseAction.CloseForSessionEnding;
}
