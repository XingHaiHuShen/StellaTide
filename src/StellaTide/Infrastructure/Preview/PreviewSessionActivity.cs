using StellaTide.Application;

namespace StellaTide.Infrastructure.Preview;

// The separate taskbar preview supplies animation samples. Keep usage preview
// independent of the user's listener, CLI, hook configuration and reminders.
internal sealed class PreviewSessionActivity : ICodexActivitySignalSource, IActivityHookSetupService
{
    public event Action<CodexActivitySignal>? SignalReceived { add { } remove { } }
    public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public void AcknowledgeCompletion(CodexActivitySignal start) { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public Task<ActivityHookSetupStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ActivityHookSetupStatus(ActivityHookSetupState.Active));
    public ActivityHookChangePreview PrepareChange(ActivityHookChangeKind kind) => new(kind, false, string.Empty);
    public void ApplyChange(ActivityHookChangePreview preview) { }
}
