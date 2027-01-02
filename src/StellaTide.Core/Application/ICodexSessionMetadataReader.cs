namespace StellaTide.Application;

public sealed record CodexSessionMetadata(string? Title, string? Source);

public interface ICodexSessionMetadataReader
{
    Task<IReadOnlyDictionary<string, CodexSessionMetadata>> ReadAsync(
        IReadOnlyList<string> sessionIds, CancellationToken cancellationToken);

    // Ephemeral Claudian threads have no Codex record. Readers without the
    // companion keep the local side-chat number and never query their IDs.
    Task<IReadOnlyDictionary<string, CodexSessionMetadata>> ReadSideChatsAsync(
        IReadOnlyList<string> sessionIds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, CodexSessionMetadata>>(
            System.Collections.ObjectModel.ReadOnlyDictionary<string, CodexSessionMetadata>.Empty);
}
