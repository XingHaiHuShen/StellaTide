namespace StellaTide.Application;

public sealed record CodexSessionMetadata(string? Title, string? Source);

public interface ICodexSessionMetadataReader
{
    Task<IReadOnlyDictionary<string, CodexSessionMetadata>> ReadAsync(
        IReadOnlyList<string> sessionIds, CancellationToken cancellationToken);
}
