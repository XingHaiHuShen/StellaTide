namespace StellaTide.Application;

public enum CodexTurnStatus
{
    Unknown,
    Running,
    Completed,
    Interrupted,
    Failed,
    NotLoaded,
    WaitingForApproval,
    WaitingForAnswer
}

public readonly record struct CodexTurnObservation(CodexTurnStatus Status, DateTimeOffset? CompletedAt = null)
{
    // A later turn can retire a recovered start without proving how the old turn ended.
    internal bool Superseded { get; init; }
}

public interface ICodexTurnCompletionReader
{
    Task<CodexTurnObservation> ReadStatusAsync(string sessionId, string turnId, CancellationToken cancellationToken);
}
