using System.Text.Json;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Codex;

public sealed class CodexSessionMetadataReader(ICodexAppServerSession session) : ICodexSessionMetadataReader
{
    private const int MaximumThreadIds = 100;
    private static readonly string[] SourceKinds = ["appServer", "vscode", "cli", "exec"];

    public async Task<IReadOnlyDictionary<string, CodexSessionMetadata>> ReadAsync(
        IReadOnlyList<string> sessionIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        cancellationToken.ThrowIfCancellationRequested();
        var metadata = new Dictionary<string, CodexSessionMetadata>(StringComparer.Ordinal);
        var validIds = sessionIds.Where(id => id is { Length: 36 } &&
            Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty).Distinct(StringComparer.Ordinal);
        foreach (var ids in validIds.Chunk(MaximumThreadIds))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await session.RequestOptionalAsync("thread/list", new
            {
                includedThreadIds = ids,
                limit = ids.Length,
                useStateDbOnly = true,
                sourceKinds = SourceKinds
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (response.ValueKind != JsonValueKind.Object ||
                !response.TryGetProperty("data", out var threads) || threads.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var thread in threads.EnumerateArray())
            {
                // sessionId is shared across a thread tree. Only the exact requested thread owns its title.
                if (thread.ValueKind != JsonValueKind.Object || Text(thread, "id") is not { } id ||
                    !ids.Contains(id, StringComparer.Ordinal))
                {
                    continue;
                }
                // A preview may contain the first prompt. Never use it to fill a missing name.
                var title = Text(thread, "name")?.Trim().ReplaceLineEndings(" ").Replace('\t', ' ');
                metadata.TryAdd(id, new(string.IsNullOrWhiteSpace(title) ? null : title, Source(thread)));
            }
        }
        return metadata;
    }

    // The creator and the current client may differ. Several clients use the generic appServer source.
    private static string? Source(JsonElement thread) => Text(thread, "originator") switch
    {
        "Codex Desktop" or "codex_desktop" => "Codex Desktop",
        "claudian" => "Claudian",
        "codex_vscode" => "VS Code",
        _ => Text(thread, "source") switch
        {
            "cli" or "exec" => "Codex CLI",
            "vscode" => "VS Code",
            _ => null
        }
    };

    private static string? Text(JsonElement thread, string key) =>
        thread.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;
}
