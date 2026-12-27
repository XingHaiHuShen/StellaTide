using System.Text.Json;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Codex;

public sealed class CodexSessionMetadataReader(ICodexAppServerSession session) : ICodexSessionMetadataReader
{
    private readonly CodexThreadLookup _lookup = new(session);

    public async Task<IReadOnlyDictionary<string, CodexSessionMetadata>> ReadAsync(
        IReadOnlyList<string> sessionIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        cancellationToken.ThrowIfCancellationRequested();
        var metadata = new Dictionary<string, CodexSessionMetadata>(StringComparer.Ordinal);
        var validIds = sessionIds.Where(id => id is { Length: 36 } &&
            Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty).Distinct(StringComparer.Ordinal);
        List<string>? missing = null;
        foreach (var ids in validIds.Chunk(CodexThreadLookup.MaximumThreadIds))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await session.RequestOptionalAsync("thread/list",
                CodexThreadLookup.ListParameters(ids), cancellationToken).ConfigureAwait(false);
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
                metadata.TryAdd(id, ReadMetadata(thread));
            }
            foreach (var id in ids)
            {
                if (!metadata.ContainsKey(id)) (missing ??= []).Add(id);
            }
        }
        if (missing is not null)
        {
            await _lookup.ReadAttachedAsync(missing, (id, thread, _) => metadata.Add(id, ReadMetadata(thread)),
                cancellationToken).ConfigureAwait(false);
        }
        return metadata;
    }

    private static CodexSessionMetadata ReadMetadata(JsonElement thread)
    {
        // A preview may contain the first prompt. Never use it to fill a missing name.
        var title = Text(thread, "name")?.Trim().ReplaceLineEndings(" ").Replace('\t', ' ');
        return new(string.IsNullOrWhiteSpace(title) ? null : title, Source(thread));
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
        thread.TryGetProperty(key, out var field) ? field.TextOrNull() : null;
}
