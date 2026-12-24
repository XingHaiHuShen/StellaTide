using System.IO;
using System.Text.Json;

namespace StellaTide.Infrastructure.Codex;

internal sealed class CodexThreadLookup(ICodexAppServerSession session, CancellationToken cancellationToken) : IDisposable
{
    internal const int MaximumThreadIds = 100;
    private static readonly string[] SourceKinds = ["appServer", "vscode", "cli", "exec"];
    private CancellationTokenSource? _attachedBudget;

    public void Dispose() => _attachedBudget?.Dispose();

    internal static object ListParameters(string[] ids) => new
    {
        includedThreadIds = ids,
        limit = ids.Length,
        useStateDbOnly = true,
        sourceKinds = SourceKinds
    };

    // Ordinary thread/list hides attached chats even with an explicit ID filter.
    // Resolve only missing IDs, without loading turns or following the owner.
    internal async Task<(JsonElement Thread, JsonElement Receipt)?> ReadAttachedAsync(string threadId)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Share a shorter deadline across every extra lookup in this refresh. A stalled
        // side chat must not use up the caller's timeout and lose the ordinary results.
        if (_attachedBudget is null)
        {
            _attachedBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _attachedBudget.CancelAfter(TimeSpan.FromSeconds(1));
        }
        if (_attachedBudget.IsCancellationRequested)
        {
            return null;
        }

        JsonElement response;
        try
        {
            response = await session.RequestOptionalAsync("thread/read",
                new { threadId, includeTurns = false }, _attachedBudget.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or OperationCanceledException)
        {
            // A missing or inaccessible thread must not discard the rest of the batch.
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (_attachedBudget.IsCancellationRequested || response.ValueKind != JsonValueKind.Object ||
            !response.TryGetProperty("thread", out var thread) || thread.ValueKind != JsonValueKind.Object ||
            !thread.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || !id.ValueEquals(threadId) ||
            !id.TryGetGuid(out var child) || child == Guid.Empty ||
            !thread.TryGetProperty("attachedToThreadId", out var owner) || owner.ValueKind != JsonValueKind.String ||
            !owner.TryGetGuid(out var parent) || parent == Guid.Empty || parent == child ||
            (thread.TryGetProperty("ephemeral", out var ephemeral) && ephemeral.ValueKind != JsonValueKind.False) ||
            !thread.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.String ||
            !SourceKinds.Contains(source.GetString(), StringComparer.Ordinal))
        {
            return null;
        }

        response.TryGetProperty("readState", out var receipt);
        return (thread, receipt);
    }
}
