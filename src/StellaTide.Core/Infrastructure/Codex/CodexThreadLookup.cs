using System.IO;
using System.Text.Json;

namespace StellaTide.Infrastructure.Codex;

internal sealed class CodexThreadLookup(ICodexAppServerSession session)
{
    internal const int MaximumThreadIds = 100;
    private static readonly string[] SourceKinds = ["appServer", "vscode", "cli", "exec"];
    private int _next;

    internal static object ListParameters(string[] ids) => new
    {
        includedThreadIds = ids,
        limit = ids.Length,
        useStateDbOnly = true,
        sourceKinds = SourceKinds
    };

    // Ordinary thread/list hides attached chats even with an explicit ID filter.
    // Finish ordinary batches first. Keep only a position between checks, never
    // a title or reply. Each reader has its own position and each call its own budget.
    internal async Task ReadAttachedAsync(List<string> missing, Action<string, JsonElement, JsonElement> accept,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(1));
        var start = _next;
        for (int offset = 0; offset < missing.Count; offset++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int index = (start + offset) % missing.Count;
            if (budget.IsCancellationRequested)
            {
                _next = index;
                return;
            }
            var id = missing[index];
            JsonElement response = default;
            try
            {
                response = await session.RequestOptionalAsync("thread/read",
                    new { threadId = id, includeTurns = false }, budget.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or OperationCanceledException)
            {
                // One missing or inaccessible thread cannot discard the other results.
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.IsCancellationRequested)
            {
                // A request interrupted after earlier reads deserves one full
                // attempt. Only skip it if it used the whole budget by itself.
                _next = offset == 0 ? (index + 1) % missing.Count : index;
                return;
            }
            if (!TryReadAttached(response, id, out var thread)) continue;
            response.TryGetProperty("readState", out var receipt);
            accept(id, thread, receipt);
        }
        _next = 0;
    }

    private static bool TryReadAttached(JsonElement response, string threadId, out JsonElement thread)
    {
        thread = default;
        return response.ValueKind == JsonValueKind.Object &&
            response.TryGetProperty("thread", out thread) && thread.ValueKind == JsonValueKind.Object &&
            thread.TryGetProperty("id", out var id) && id.TextOrNull() == threadId &&
            id.TryGetGuid(out var child) && child != Guid.Empty &&
            thread.TryGetProperty("attachedToThreadId", out var owner) && owner.ValueKind == JsonValueKind.String &&
            owner.TryGetGuid(out var parent) && parent != Guid.Empty && parent != child &&
            (!thread.TryGetProperty("ephemeral", out var ephemeral) || ephemeral.ValueKind == JsonValueKind.False) &&
            thread.TryGetProperty("source", out var source) && SourceKinds.Contains(source.TextOrNull(), StringComparer.Ordinal);
    }
}
