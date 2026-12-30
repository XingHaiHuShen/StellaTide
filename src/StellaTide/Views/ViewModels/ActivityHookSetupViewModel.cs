using System.Windows.Media;
using StellaTide.Application;
using StellaTide.Localization;

namespace StellaTide.Views.ViewModels;

public sealed class ActivityHookSetupViewModel
{
    private static readonly SolidColorBrush PendingBrush = BrushFromHex("#D6A15F");
    private static readonly SolidColorBrush DisabledBrush = BrushFromHex("#8993A0");
    private static readonly SolidColorBrush ReadyBrush = BrushFromHex("#68B88A");
    private static readonly SolidColorBrush ErrorBrush = BrushFromHex("#E16D76");

    private ActivityHookSetupViewModel()
    {
    }

    public string StatusLabel { get; private init; } = Strings.Get("Activity_Checking");

    public string Description { get; private init; } =
        Strings.Get("Activity_CheckingDescription");

    public System.Windows.Media.Brush StatusBrush { get; private init; } = PendingBrush;

    public bool CanInstall { get; private init; }

    public bool CanOpenCodex { get; private init; }

    public bool CanUninstall { get; private init; }

    public bool CanRefresh { get; private init; }

    public string CodexActionLabel { get; private init; } = Strings.Get("Activity_OpenInCodex");

    public string InstallActionLabel { get; private init; } = Strings.Get("Activity_ReviewHooks");

    public static ActivityHookSetupViewModel Loading() => new();

    public static ActivityHookSetupViewModel Disabled(bool removed = false, string? error = null) => new()
    {
        StatusLabel = Strings.Get("Activity_Off"),
        Description = Strings.Get(error ?? (removed ? "Activity_NoHooks" : "Activity_OffDescription")),
        StatusBrush = DisabledBrush,
        CanUninstall = !removed
    };

    public static ActivityHookSetupViewModel FromStatus(ActivityHookSetupStatus status) =>
        status.State switch
        {
            ActivityHookSetupState.NotInstalled => new ActivityHookSetupViewModel
            {
                StatusLabel = Strings.Get("Activity_SetupRequired"),
                Description = Strings.Get("Activity_SetupRequiredDescription"),
                CanInstall = true,
                CanRefresh = true
            },
            ActivityHookSetupState.UpdateRequired => new ActivityHookSetupViewModel
            {
                StatusLabel = Strings.Get("Activity_UpdateAvailable"),
                Description = Strings.Get(status.LifecycleHooksActive
                    ? "Activity_AddPermission" : "Activity_UpdateDescription"),
                InstallActionLabel = Strings.Get("Activity_ReviewUpdate"),
                CanInstall = true,
                CanUninstall = true,
                CanRefresh = true
            },
            ActivityHookSetupState.ApprovalRequired => new ActivityHookSetupViewModel
            {
                StatusLabel = Strings.Get("Activity_OneStepLeft"),
                Description = Strings.Get(status.LifecycleHooksActive
                    ? "Activity_TrustPermission" : "Activity_ApprovalDescription"),
                CodexActionLabel = Strings.Get("Activity_ApproveInCodex"),
                CanOpenCodex = true,
                CanUninstall = true,
                CanRefresh = true
            },
            ActivityHookSetupState.Active => new ActivityHookSetupViewModel
            {
                StatusLabel = Strings.Get("Activity_Ready"),
                Description = Strings.Get("Activity_ReadyDescription"),
                StatusBrush = ReadyBrush,
                CanUninstall = true,
                CanRefresh = true
            },
            ActivityHookSetupState.Modified => new ActivityHookSetupViewModel
            {
                StatusLabel = Strings.Get("Activity_ReviewRequired"),
                Description = Strings.Get(status.LifecycleHooksActive
                    ? "Activity_TrustPermission" : "Activity_ModifiedDescription"),
                CodexActionLabel = Strings.Get("Activity_ReviewInCodex"),
                CanOpenCodex = true,
                CanUninstall = true,
                CanRefresh = true
            },
            ActivityHookSetupState.HooksDisabled => new ActivityHookSetupViewModel
            {
                StatusLabel = Strings.Get("Activity_HooksDisabled"),
                Description = Strings.Get("Activity_HooksDisabledDescription"),
                StatusBrush = ErrorBrush,
                CanUninstall = status.HasInstalledHandlers,
                CanRefresh = true
            },
            ActivityHookSetupState.InstalledStatusUnavailable => new ActivityHookSetupViewModel
            {
                StatusLabel = Strings.Get("Activity_StatusUnavailable"),
                Description = status.LifecycleHooksActive
                    ? Strings.Get("Activity_PermissionUnavailable")
                    : status.Detail is null
                    ? Strings.Get("Activity_StatusUnavailableDescription")
                    : Strings.Format("Activity_StatusUnavailableWithDetail", status.Detail),
                CodexActionLabel = Strings.Get("Activity_OpenHooksInCodex"),
                CanOpenCodex = true,
                CanUninstall = true,
                CanRefresh = true
            },
            _ => new ActivityHookSetupViewModel
            {
                StatusLabel = Strings.Get("Activity_SetupUnavailable"),
                Description = status switch
                {
                    { DetailResourceKey: { } key } => Strings.Get(key),
                    { Detail: { } detail } => Strings.Format("Activity_SetupErrorDetail", detail),
                    _ => Strings.Get("Activity_SetupUnavailableDescription")
                },
                StatusBrush = ErrorBrush,
                CanRefresh = true
            }
        };

    public static ActivityHookSetupViewModel Error(string message) => new()
    {
        StatusLabel = Strings.Get("Activity_SetupUnavailable"),
        Description = message,
        StatusBrush = ErrorBrush,
        CanRefresh = true
    };

    private static SolidColorBrush BrushFromHex(string color)
    {
        // The summary and details share this brush. A mutable Freezable tracks its consumers.
        var brush = new SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}
