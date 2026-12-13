using System.Text.Json;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Codex;

public sealed class CodexReadStateReader(ICodexAppServerSession session) : ICodexReadStateReader
{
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
                id.Length == 36 && Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty)
            {
                validIds.Add(id);
            }
        }

        using var lookup = new CodexThreadLookup(session, cancellationToken);
        foreach (var ids in validIds.Chunk(CodexThreadLookup.MaximumThreadIds))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await session.RequestAsync("thread/list",
                CodexThreadLookup.ListParameters(ids), cancellationToken).ConfigureAwait(false);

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
                else if (MissingFromList(response, id) &&
                    await lookup.ReadAttachedAsync(id).ConfigureAwait(false) is { } attached)
                {
                    states[id] = ReadReceipt(attached.Receipt);
                }
            }
        }
        return states;
    }

    // Listed threads without a receipt are ineligible. Inspect only IDs, never names or previews.
    private static bool MissingFromList(JsonElement response, string id) =>
        response.TryGetProperty("data", out var items) && items.ValueKind == JsonValueKind.Array &&
        !items.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty("id", out var key) && key.ValueKind == JsonValueKind.String && key.ValueEquals(id));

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
