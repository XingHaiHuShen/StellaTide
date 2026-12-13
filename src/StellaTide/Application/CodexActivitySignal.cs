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
    bool Recovered = false);
