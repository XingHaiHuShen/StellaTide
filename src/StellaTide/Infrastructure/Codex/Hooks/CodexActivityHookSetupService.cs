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
        if (configurationPlan.Error is not null)
        {
            var hooksDisabled = configurationPlan.ErrorKind ==
                CodexHookConfigurationErrorKind.HooksDisabled;
            var hasInstalledHandlers = false;
            if (hooksDisabled)
            {
                var uninstallPlan = _configurationManager.PlanUninstall();
                hasInstalledHandlers = uninstallPlan.Error is null && uninstallPlan.HasChanges;
            }

            return new ActivityHookSetupStatus(
                hooksDisabled
                    ? ActivityHookSetupState.HooksDisabled
                    : ActivityHookSetupState.Error,
                configurationPlan.Error,
                hasInstalledHandlers);
        }

        if (configurationPlan.HasChanges && !configurationPlan.PermissionOnlyUpdate)
        {
            return new ActivityHookSetupStatus(
                configurationPlan.HasRecognizedHandlers
                    ? ActivityHookSetupState.UpdateRequired
                    : ActivityHookSetupState.NotInstalled);
        }

        try
        {
            var result = await _session.RequestAsync(
                    "hooks/list",
                    new { cwds = new[] { _workingDirectory } },
                    cancellationToken)
                .ConfigureAwait(false);
            var lifecycle = CodexHookTrustStatusParser.ParseLifecycle(result);
            if (configurationPlan.PermissionOnlyUpdate)
            {
                return new ActivityHookSetupStatus(ActivityHookSetupState.UpdateRequired)
                {
                    LifecycleHooksActive = lifecycle == CodexHookTrustEvaluation.Active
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
            if (configurationPlan.PermissionOnlyUpdate)
            {
                return new ActivityHookSetupStatus(ActivityHookSetupState.UpdateRequired);
            }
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
        EnsureValid(plan);
        return new ActivityHookChangePreview(kind, plan.HasChanges, plan.ProposedContent);
    }

    internal static void ApplyChange(CodexHookConfigurationManager configuration, ActivityHookChangePreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var currentPlan = CreatePlan(configuration, preview.Kind);
        EnsureValid(currentPlan);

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

    private static void EnsureValid(CodexHookConfigurationPlan plan)
    {
        if (plan.Error is not null)
        {
            throw new InvalidOperationException(plan.Error);
        }
    }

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
            _ => new ActivityHookSetupStatus(ActivityHookSetupState.InstalledStatusUnavailable)
        };
}
