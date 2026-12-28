using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Codex;

// A rollout can contain both per-response records and delayed token_count snapshots.
// Keep only daily aggregates and enough state to validate the next increment.
internal sealed class CodexUsageAnalysisIndex
{
    private string? _owner;
    private string? _activeTurn;
    private string? _contextTurn;
    private string? _contextModel;
    private bool _inherited;
    private long? _responseTotal;
    private Queue<string>? _recentResponses;
    private DateOnly? _missingThrough;

    internal Dictionary<DateOnly, UsageTotals> Days { get; } = new();
    internal DateOnly? MissingThrough => _missingThrough;
    internal DateOnly LastDay => Days.Keys.Append(_missingThrough.GetValueOrDefault()).Max();

    internal void Prune(DateOnly firstDay)
    {
        foreach (var day in Days.Keys.Where(day => day < firstDay).ToArray()) Days.Remove(day);
        if (_missingThrough < firstDay) _missingThrough = null;
    }

    internal bool IsRelevant(ReadOnlySpan<byte> prefix) =>
        prefix.IndexOf("\"token_usage_record\""u8) >= 0 ||
        (_responseTotal is null &&
            (prefix.IndexOf("\"session_meta\""u8) >= 0 || prefix.IndexOf("\"turn_context\""u8) >= 0 ||
             prefix.IndexOf("\"task_started\""u8) >= 0 || prefix.IndexOf("\"turn_started\""u8) >= 0 ||
             prefix.IndexOf("\"task_complete\""u8) >= 0 || prefix.IndexOf("\"turn_complete\""u8) >= 0 ||
             prefix.IndexOf("\"turn_aborted\""u8) >= 0 || prefix.IndexOf("\"thread_settings_applied\""u8) >= 0));

    internal void Observe(JsonElement root, JsonElement payload, long previousSnapshot,
        DateOnly firstDay, TimeZoneInfo localZone)
    {
        switch (Text(root, "type"))
        {
            case "session_meta" when _owner is null:
                _owner = Text(payload, "id");
                _inherited = Text(payload, "forked_from_id") != null || Text(payload, "parent_thread_id") != null;
                break;
            case "token_usage_record":
                if (root.TryGetProperty("timestamp", out var time) && time.ValueKind == JsonValueKind.String &&
                    time.TryGetDateTimeOffset(out var timestamp))
                {
                    ObserveResponse(payload, previousSnapshot, LocalDay(timestamp, localZone), firstDay);
                }
                break;
            case "turn_context":
                _contextTurn = Text(payload, "turn_id");
                _contextModel = _activeTurn is null || _contextTurn == _activeTurn ? Text(payload, "model") : null;
                break;
            case "event_msg":
                switch (Text(payload, "type"))
                {
                    case "thread_settings_applied":
                        // A copied fork can start with its parent's entire snapshot history.
                        if (_owner is not null && Text(payload, "thread_id") is { } thread)
                        {
                            if (_inherited || thread != _owner) _activeTurn = _contextModel = null;
                            _inherited = thread != _owner;
                        }
                        break;
                    case "task_started" or "turn_started":
                        _activeTurn = Text(payload, "turn_id");
                        _contextModel = null;
                        break;
                    case "task_complete" or "turn_complete" or "turn_aborted":
                        _activeTurn = null;
                        _contextModel = null;
                        break;
                }
                break;
        }
    }

    private void ObserveResponse(JsonElement payload, long previousSnapshot, DateOnly day, DateOnly firstDay)
    {
        if (_owner is null || Text(payload, "thread_id") is not { } thread)
        {
            _inherited = true;
            if (day >= firstDay) MarkMissing(day);
            return;
        }
        if (thread != _owner)
        {
            _inherited = true;
            return;
        }
        if (Text(payload, "response_id") is not { } response ||
            !payload.TryGetProperty("usage", out var usage) || Number(usage, "total_tokens") is not { } last ||
            !payload.TryGetProperty("thread_token_usage", out var threadUsage) ||
            Number(threadUsage, "total_tokens") is not { } total || total < last)
        {
            if (day >= firstDay) MarkMissing(day);
            return;
        }
        if (last == 0) return;

        // The first owned response proves its own usage, even on a resumed thread.
        // Retain an older snapshot prefix only when it ends exactly at this baseline.
        var baseline = total - last;
        if (_responseTotal is null)
        {
            _activeTurn = _contextTurn = _contextModel = null;
            if (Days.Count > 0 && baseline != previousSnapshot)
            {
                MarkMissing(LastDay);
                Days.Clear();
            }
        }

        // Replayed records carry the same cumulative counts. Never lower the high-water
        // mark or retain an unbounded collection of response identifiers.
        var previous = _responseTotal ?? baseline;
        if (total <= previous)
        {
            if (total < previous && day >= firstDay) MarkMissing(day);
            return;
        }
        _responseTotal = total;
        // A short replay can have an inconsistent, larger total. Remember just
        // the latest IDs, even when a stream interleaves several responses.
        _recentResponses ??= new(8);
        var duplicate = _recentResponses.Contains(response);
        if (_recentResponses.Count == 8) _recentResponses.Dequeue();
        _recentResponses.Enqueue(response);
        if (day < firstDay) return;
        if (baseline != previous || duplicate)
        {
            MarkMissing(day);
            return;
        }
        Add(day, usage, last, Text(payload, "model"));
    }

    internal void ObserveSnapshot(JsonElement payload, JsonElement latest, DateOnly day, long last, long total, bool isIncrement)
    {
        // Counts can repeat after a rate-limit refresh, or arrive after the response's
        // tools finish on a different day. Never add both representations.
        if (_responseTotal is { } covered)
        {
            // Delayed snapshots may cover several requests, even across midnight.
            // Only a counter beyond all native responses proves a gap.
            if (total > covered) MarkMissing(day);
            return;
        }
        if (_inherited || (Text(payload, "thread_id") is { } thread && thread != _owner)) return;
        if (!isIncrement)
        {
            MarkMissing(day);
            return;
        }
        var turn = Text(payload, "turn_id");
        var model = turn is null || turn == _contextTurn ? _contextModel : null;
        Add(day, latest, last, model);
    }

    private void Add(DateOnly day, JsonElement usage, long total, string? model)
    {
        var values = new UsageBreakdown(total, Number(usage, "input_tokens"),
            Number(usage, "cached_input_tokens"), Number(usage, "cache_write_input_tokens"),
            Number(usage, "output_tokens"), Number(usage, "reasoning_output_tokens"));
        if (values is { Input: 0, Output: 0 }) return; // Locally recomputed context estimate.
        Days[day] = Days.GetValueOrDefault(day).Add(TokenSourceProfile.Codex.Analyze(values, model));
    }

    private void MarkMissing(DateOnly day)
    {
        if (!_missingThrough.HasValue || _missingThrough < day) _missingThrough = day;
    }

    // A session_meta line can exceed the event limit because of instructions and tool
    // definitions. Read only the bounded header prefix. All other oversized events stay skipped.
    internal void ObserveOversize(ReadOnlySpan<byte> line, DateOnly firstDay, TimeZoneInfo localZone)
    {
        var prefix = line[..Math.Min(256, line.Length)];
        if (!IsRelevant(prefix) && prefix.IndexOf("\"token_count\""u8) < 0) return;
        try
        {
            var reader = new Utf8JsonReader(line, isFinalBlock: false, state: default);
            var day = firstDay;
            var header = false;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
                if (reader.ValueTextEquals("timestamp"u8) && reader.Read() &&
                    reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out var timestamp))
                {
                    day = LocalDay(timestamp, localZone);
                }
                else if (reader.ValueTextEquals("type"u8) && reader.Read() && reader.TokenType == JsonTokenType.String)
                {
                    header = reader.ValueTextEquals("session_meta"u8);
                    if (reader.ValueTextEquals("turn_context"u8) || reader.ValueTextEquals("event_msg"u8))
                    {
                        _contextModel = null;
                    }
                    if (day >= firstDay && (reader.ValueTextEquals("token_usage_record"u8) ||
                        reader.ValueTextEquals("event_msg"u8) && prefix.IndexOf("\"token_count\""u8) >= 0))
                    {
                        MarkMissing(day);
                    }
                    if (!header || _owner is not null) return;
                }
                else if (header && reader.ValueTextEquals("payload"u8) && reader.Read() &&
                    reader.TokenType == JsonTokenType.StartObject)
                {
                    ReadHeaderPrefix(ref reader);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Ignore an invalid header. No native usage can be attributed without an owner.
        }
    }

    private void ReadHeaderPrefix(ref Utf8JsonReader reader)
    {
        while (reader.Read() && reader.CurrentDepth >= 2)
        {
            if (reader.CurrentDepth != 2 || reader.TokenType != JsonTokenType.PropertyName) continue;
            if (reader.ValueTextEquals("base_instructions"u8)) return;
            var id = reader.ValueTextEquals("id"u8);
            if (!id && !reader.ValueTextEquals("forked_from_id"u8) && !reader.ValueTextEquals("parent_thread_id"u8))
                continue;
            if (!reader.Read() || reader.TokenType != JsonTokenType.String) continue;
            if (id) _owner = Bounded(reader.GetString());
            else _inherited = true;
        }
    }

    private static DateOnly LocalDay(DateTimeOffset time, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, zone).DateTime);

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? Bounded(value.TextOrNull()) : null;

    private static string? Bounded(string? text) =>
        text is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static long? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0 ? number : null;
}
