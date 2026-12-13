namespace StellaTide.Application;

public enum CodexTurnStatus
{
    Unknown,
    Running,
    Completed,
    Interrupted,
    Failed,
    NotLoaded,
    WaitingForApproval
}

public interface ICodexTurnCompletionReader
{
    Task<CodexTurnStatus> ReadStatusAsync(string sessionId, string turnId, CancellationToken cancellationToken);
}
