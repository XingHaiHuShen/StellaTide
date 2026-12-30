namespace StellaTide.Application;

internal sealed class HookPositionConflictException()
    : InvalidOperationException(Localization.Strings.Get(HookPositionConflictException.ResourceKey))
{
    internal const string ResourceKey = "Activity_HookPositionConflict";
    internal bool PermissionOnlyUpdate { get; init; }
}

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
    internal string? DetailResourceKey { get; init; }

    // Existing activity recovery stays enabled while the permission hook is pending.
    public bool LifecycleHooksActive { get; init; } = State == ActivityHookSetupState.Active;

    // A setup message can describe the permission hook or a file error. Only a
    // temporary interruption of lifecycle verification keeps the old log cursor.
    internal bool PreserveRecoveryCursor { get; init; } = State == ActivityHookSetupState.InstalledStatusUnavailable;
}

public sealed record ActivityHookChangePreview(
    ActivityHookChangeKind Kind,
    bool HasChanges,
    string ProposedContent);
