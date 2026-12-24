using System.Text.Json;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Codex;

public sealed class CodexTurnCompletionReader(ICodexAppServerSession session) : ICodexTurnCompletionReader, IAsyncDisposable
{
    public ValueTask DisposeAsync() => session.DisposeAsync();

    public async Task<CodexTurnObservation> ReadStatusAsync(
        string sessionId, string turnId, CancellationToken cancellationToken)
    {
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement result;
            try
            {
                result = await session.RequestAsync(
                    "thread/turns/list",
                    new { threadId = sessionId, cursor, limit = 100, sortDirection = "desc", itemsView = "notLoaded" },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (CodexThreadNotLoadedException.Identify(ex) is { } thread &&
                thread == sessionId)
            {
                return new(CodexTurnStatus.NotLoaded);
            }
            if (result.ValueKind != JsonValueKind.Object ||
                !result.TryGetProperty("data", out var turns) || turns.ValueKind != JsonValueKind.Array)
            {
                return new(CodexTurnStatus.Unknown);
            }

            foreach (var turn in turns.EnumerateArray())
            {
                if (turn.ValueKind == JsonValueKind.Object &&
                    turn.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                    string.Equals(id.GetString(), turnId, StringComparison.Ordinal))
                {
                    return ReadStatus(turn);
                }
            }

            cursor = result.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String
                ? next.GetString()
                : null;
        }
        while (!string.IsNullOrEmpty(cursor) && seenCursors.Add(cursor));

        return new(CodexTurnStatus.Unknown);
    }

    private static CodexTurnObservation ReadStatus(JsonElement turn)
    {
        if (!turn.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
        {
            return new(CodexTurnStatus.Unknown);
        }

        // A separate app-server can reconstruct a running turn as interrupted without an end time.
        if (!turn.TryGetProperty("completedAt", out var end) || end.ValueKind == JsonValueKind.Null)
        {
            return new(status.ValueEquals("inProgress") ? CodexTurnStatus.Running : CodexTurnStatus.Unknown);
        }

        if (end.ValueKind != JsonValueKind.Number || !end.TryGetInt64(out var timestamp) ||
            timestamp <= 0 || timestamp > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return new(CodexTurnStatus.Unknown);
        }

        var completedAt = DateTimeOffset.FromUnixTimeSeconds(timestamp);
        return status.GetString() switch
        {
            "completed" => new(CodexTurnStatus.Completed, completedAt),
            "interrupted" => new(CodexTurnStatus.Interrupted, completedAt),
            "failed" => new(CodexTurnStatus.Failed, completedAt),
            _ => new(CodexTurnStatus.Unknown)
        };
    }
}

// A host that redacts app-server errors can keep the one recovery signal we
// need without carrying the original message or loosening the exact ID check.
internal sealed class CodexThreadNotLoadedException(string threadId) : InvalidOperationException("Thread not loaded.")
{
    private const string Prefix = "Codex app-server error -32600: thread not loaded: ";
    private string ThreadId => threadId;

    internal static string? Identify(InvalidOperationException error) =>
        error is CodexThreadNotLoadedException known ? known.ThreadId :
        error.Message.StartsWith(Prefix, StringComparison.Ordinal) ? error.Message[Prefix.Length..] : null;
}
