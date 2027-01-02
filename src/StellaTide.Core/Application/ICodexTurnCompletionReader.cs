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
    WaitingForAnswer,
    WaitingForAction
}

public readonly record struct CodexTurnObservation(CodexTurnStatus Status, DateTimeOffset? CompletedAt = null)
{
    // A strictly later start in the same history distinguishes an old Stop
    // from a new result. It alone cannot disprove a live turn or a wait.
    internal bool Superseded { get; init; }
}

public interface ICodexTurnCompletionReader
{
    Task<CodexTurnObservation> ReadStatusAsync(string sessionId, string turnId, CancellationToken cancellationToken);
}
