using StellaTide.Application;

namespace StellaTide.Infrastructure.Codex.Hooks;

public sealed class CodexActivityHookSetupService : IActivityHookSetupService
{
    private readonly CodexHookConfigurationManager _configurationManager;
    private readonly ICodexAppServerSession _session;
    private readonly string _workingDirectory;

    public CodexActivityHookSetupService(
        CodexHookConfigurationManager configurationManager,
        ICodexAppServerSession session,
        string? workingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(configurationManager);
        ArgumentNullException.ThrowIfNull(session);
        _configurationManager = configurationManager;
        _session = session;
        _workingDirectory = workingDirectory ?? Environment.CurrentDirectory;
    }

    public async Task<ActivityHookSetupStatus> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        var configurationPlan = _configurationManager.PlanInstall();
        ActivityHookSetupStatus? setup = null;
        if (configurationPlan.Error is not null)
        {
            var disabled = configurationPlan.ErrorKind == CodexHookConfigurationErrorKind.HooksDisabled;
            setup = new ActivityHookSetupStatus(
                disabled ? ActivityHookSetupState.HooksDisabled : ActivityHookSetupState.Error,
                configurationPlan.Error,
                disabled ? _configurationManager.PlanUninstall().HasRecognizedHandlers : configurationPlan.HasRecognizedHandlers)
            {
                DetailResourceKey = configurationPlan.HasPositionConflict ? HookPositionConflictException.ResourceKey : null,
                PreserveRecoveryCursor = configurationPlan.IsFileLocked
            };
        }
        else if (configurationPlan.HasChanges)
        {
            setup = new ActivityHookSetupStatus(
                configurationPlan.HasRecognizedHandlers
                    ? ActivityHookSetupState.UpdateRequired
                    : ActivityHookSetupState.NotInstalled);
        }
        if (setup is not null && !configurationPlan.PermissionOnlyUpdate) return setup;

        try
        {
            var result = await _session.RequestAsync(
                    "hooks/list",
                    new { cwds = new[] { _workingDirectory } },
                    cancellationToken)
                .ConfigureAwait(false);
            var lifecycle = CodexHookTrustStatusParser.ParseLifecycle(result);
            if (setup is not null)
            {
                return setup with
                {
                    LifecycleHooksActive = lifecycle == CodexHookTrustEvaluation.Active,
                    PreserveRecoveryCursor = lifecycle == CodexHookTrustEvaluation.Unavailable
                };
            }

            if (lifecycle != CodexHookTrustEvaluation.Active)
            {
                return FromTrustEvaluation(lifecycle);
            }

            return FromTrustEvaluation(CodexHookTrustStatusParser.ParsePermission(result))
                with { LifecycleHooksActive = true };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (setup is not null) return setup with { PreserveRecoveryCursor = true };
            return new ActivityHookSetupStatus(
                ActivityHookSetupState.InstalledStatusUnavailable,
                ex.Message);
        }
    }

    public ActivityHookChangePreview PrepareChange(ActivityHookChangeKind kind) =>
        PrepareChange(_configurationManager, kind);

    public void ApplyChange(ActivityHookChangePreview preview) => ApplyChange(_configurationManager, preview);

    // Reviewing and removing installed commands must work with monitoring
    // disabled, without opening the app-server used for trust checks.
    internal static ActivityHookChangePreview PrepareChange(
        CodexHookConfigurationManager configuration, ActivityHookChangeKind kind)
    {
        var plan = CreatePlan(configuration, kind);
        plan.EnsureValid();
        return new ActivityHookChangePreview(kind, plan.HasChanges, plan.ProposedContent);
    }

    internal static void ApplyChange(CodexHookConfigurationManager configuration, ActivityHookChangePreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var currentPlan = CreatePlan(configuration, preview.Kind);
        currentPlan.EnsureValid();

        if (currentPlan.HasChanges != preview.HasChanges ||
            !string.Equals(
                currentPlan.ProposedContent,
                preview.ProposedContent,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Codex hooks changed after the preview. Review the updated change and try again.");
        }

        configuration.Apply(currentPlan);
    }

    private static CodexHookConfigurationPlan CreatePlan(
        CodexHookConfigurationManager configuration, ActivityHookChangeKind kind) =>
        kind == ActivityHookChangeKind.Install
            ? configuration.PlanInstall()
            : configuration.PlanUninstall();

    private static ActivityHookSetupStatus FromTrustEvaluation(
        CodexHookTrustEvaluation evaluation) =>
        evaluation switch
        {
            CodexHookTrustEvaluation.ApprovalRequired =>
                new ActivityHookSetupStatus(ActivityHookSetupState.ApprovalRequired),
            CodexHookTrustEvaluation.Active =>
                new ActivityHookSetupStatus(ActivityHookSetupState.Active),
            CodexHookTrustEvaluation.Modified =>
                new ActivityHookSetupStatus(ActivityHookSetupState.Modified),
            CodexHookTrustEvaluation.Disabled =>
                new ActivityHookSetupStatus(ActivityHookSetupState.InstalledStatusUnavailable)
                {
                    PreserveRecoveryCursor = false
                },
            _ => new ActivityHookSetupStatus(ActivityHookSetupState.InstalledStatusUnavailable)
        };
}
