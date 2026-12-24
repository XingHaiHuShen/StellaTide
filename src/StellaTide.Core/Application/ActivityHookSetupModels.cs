namespace StellaTide.Application;

public enum ActivityHookSetupState
{
    NotInstalled,
    UpdateRequired,
    ApprovalRequired,
    Active,
    Modified,
    HooksDisabled,
    InstalledStatusUnavailable,
    Error
}

public enum ActivityHookChangeKind
{
    Install,
    Uninstall
}

public sealed record ActivityHookSetupStatus(
    ActivityHookSetupState State,
    string? Detail = null,
    bool HasInstalledHandlers = false)
{
    // Existing activity recovery stays enabled while the permission hook is pending.
    public bool LifecycleHooksActive { get; init; } = State == ActivityHookSetupState.Active;
}

public sealed record ActivityHookChangePreview(
    ActivityHookChangeKind Kind,
    bool HasChanges,
    string ProposedContent);
