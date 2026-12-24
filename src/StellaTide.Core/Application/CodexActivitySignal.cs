namespace StellaTide.Application;

public enum CodexActivitySignalKind
{
    TurnStarted,
    TurnStopped,
    SessionEnded,
    PermissionRequested,
    ToolCompleted,
    ToolBatchCompleted
}

public sealed record CodexActivitySignal(
    CodexActivitySignalKind Kind,
    string SessionId,
    string? TurnId = null,
    long TimestampTicks = 0,
    bool Recovered = false)
{
    // Only the in-process rollout reader can establish or clear this state.
    // Hook frames and recovery files have no question IDs or answer state.
    internal bool? QuestionsPending { get; init; }
}
