using System.Text.Json;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Codex;

public sealed class CodexReadStateReader(ICodexAppServerSession session) : ICodexReadStateReader
{
    private const int MaximumThreadIds = 100;
    private static readonly string[] SourceKinds = ["appServer", "vscode", "cli", "exec"];

    public async Task<IReadOnlyDictionary<string, CodexReadState>> ReadAsync(
        IReadOnlyCollection<string> sessionIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        cancellationToken.ThrowIfCancellationRequested();
        var states = new Dictionary<string, CodexReadState>(StringComparer.Ordinal);
        var validIds = new List<string>();
        foreach (var id in sessionIds)
        {
            // A single malformed ID makes the server reject the whole filter.
            if (id is not null && states.TryAdd(id, CodexReadState.Unavailable) &&
                id.Length == 36 && Guid.TryParseExact(id, "D", out _))
            {
                validIds.Add(id);
            }
        }

        foreach (var ids in validIds.Chunk(MaximumThreadIds))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await session.RequestAsync("thread/list", new
            {
                includedThreadIds = ids,
                limit = ids.Length,
                useStateDbOnly = true,
                sourceKinds = SourceKinds
            }, cancellationToken).ConfigureAwait(false);

            // Only consult receipts for requested IDs. The sibling data array can contain previews.
            if (response.ValueKind != JsonValueKind.Object ||
                !response.TryGetProperty("readStates", out var receipts) || receipts.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            foreach (var id in ids)
            {
                if (receipts.TryGetProperty(id, out var receipt))
                {
                    states[id] = ReadReceipt(receipt);
                }
            }
        }
        return states;
    }

    private static CodexReadState ReadReceipt(JsonElement receipt)
    {
        if (receipt.ValueKind != JsonValueKind.Object || !HasText(receipt, "revision") ||
            !receipt.TryGetProperty("firstUnread", out var position))
        {
            return CodexReadState.Unavailable;
        }
        if (position.ValueKind == JsonValueKind.Null)
        {
            return CodexReadState.Read;
        }
        if (position.ValueKind != JsonValueKind.Object || !position.TryGetProperty("type", out var type) ||
            type.ValueKind != JsonValueKind.String)
        {
            return CodexReadState.Unavailable;
        }

        // Codex returns the earliest unread turn, which may predate the latest result.
        return type.ValueEquals("threadStart") || (type.ValueEquals("turn") && HasText(position, "turnId"))
            ? CodexReadState.Unread
            : CodexReadState.Unavailable;
    }

    private static bool HasText(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString());
}
