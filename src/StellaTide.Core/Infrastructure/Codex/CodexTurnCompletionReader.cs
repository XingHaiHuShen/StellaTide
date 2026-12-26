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
        long latestStart = 0;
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
                if (turn.ValueKind != JsonValueKind.Object ||
                    !turn.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String)
                {
                    continue;
                }
                if (id.ValueEquals(turnId))
                {
                    return ReadStatus(turn, latestStart);
                }

                // Descending history can span pages. Position alone is not proof of a later start.
                if (StartedAt(turn) is { } startedAt && startedAt > latestStart &&
                    !string.IsNullOrWhiteSpace(id.GetString()) &&
                    turn.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String &&
                    status.GetString() is "inProgress" or "completed" or "interrupted" or "failed")
                {
                    latestStart = startedAt;
                }
            }

            cursor = result.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String
                ? next.GetString()
                : null;
        }
        while (!string.IsNullOrEmpty(cursor) && seenCursors.Add(cursor));

        return new(CodexTurnStatus.Unknown);
    }

    private static long? StartedAt(JsonElement turn) =>
        turn.TryGetProperty("startedAt", out var start) ? UnixSeconds(start) : null;

    private static long? UnixSeconds(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds) &&
        seconds > 0 && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds() ? seconds : null;

    private static CodexTurnObservation ReadStatus(JsonElement turn, long latestStart)
    {
        if (!turn.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
        {
            return new(CodexTurnStatus.Unknown);
        }

        // A separate app-server can reconstruct a running turn as interrupted without an end time.
        if (!turn.TryGetProperty("completedAt", out var end) || end.ValueKind == JsonValueKind.Null)
        {
            if (status.ValueEquals("inProgress"))
            {
                return new(CodexTurnStatus.Running);
            }
            return new(CodexTurnStatus.Unknown)
            {
                Superseded = status.ValueEquals("interrupted") && StartedAt(turn) < latestStart
            };
        }

        if (UnixSeconds(end) is not { } timestamp)
        {
            return new(CodexTurnStatus.Unknown);
        }

        var completedAt = DateTimeOffset.FromUnixTimeSeconds(timestamp);
        CodexTurnObservation result = status.GetString() switch
        {
            "completed" => new(CodexTurnStatus.Completed, completedAt),
            "interrupted" => new(CodexTurnStatus.Interrupted, completedAt),
            "failed" => new(CodexTurnStatus.Failed, completedAt),
            _ => new(CodexTurnStatus.Unknown)
        };
        return result.Status == CodexTurnStatus.Unknown ? result :
            result with { Superseded = StartedAt(turn) < latestStart };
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
