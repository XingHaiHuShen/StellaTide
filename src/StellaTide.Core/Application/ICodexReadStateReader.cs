namespace StellaTide.Application;

public enum CodexReadState
{
    Unavailable,
    Read,
    Unread
}

public interface ICodexReadStateReader
{
    Task<IReadOnlyDictionary<string, CodexReadState>> ReadAsync(
        IReadOnlyCollection<string> sessionIds, CancellationToken cancellationToken);
}
