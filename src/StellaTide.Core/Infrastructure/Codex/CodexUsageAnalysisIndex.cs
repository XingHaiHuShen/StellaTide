using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Codex;

// A rollout can contain both per-response records and delayed token_count snapshots.
// Keep only daily aggregates and enough state to validate the next increment.
internal sealed class CodexUsageAnalysisIndex
{
    private string? _activeTurn;
    private string? _contextTurn;
    private string? _contextModel;
    private bool _unattributedResponse;
    private long? _responseTotal;
    private Queue<string>? _recentResponses;
    private DateOnly? _missingThrough;

    internal Dictionary<DateOnly, UsageTotals> Days { get; } = new();
    internal bool UndatedGap { get; private set; }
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
            (prefix.IndexOf("\"turn_context\""u8) >= 0 ||
             prefix.IndexOf("\"task_started\""u8) >= 0 || prefix.IndexOf("\"turn_started\""u8) >= 0 ||
             prefix.IndexOf("\"task_complete\""u8) >= 0 || prefix.IndexOf("\"turn_complete\""u8) >= 0 ||
             prefix.IndexOf("\"turn_aborted\""u8) >= 0));

    internal void ObserveSettings(bool inherited)
    {
        if (inherited || _unattributedResponse) _activeTurn = _contextTurn = _contextModel = null;
        _unattributedResponse = false;
    }

    internal void ObserveContext(JsonElement root, JsonElement payload)
    {
        switch (Text(root, "type"))
        {
            case "turn_context":
                _contextTurn = Text(payload, "turn_id");
                _contextModel = _activeTurn is null || _contextTurn == _activeTurn ? Text(payload, "model") : null;
                break;
            case "event_msg":
                switch (Text(payload, "type"))
                {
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

    internal void ObserveResponse(JsonElement payload, bool? owned, long previousSnapshot, DateOnly? day, DateOnly firstDay)
    {
        if (owned == false) return;
        if (owned is null) _unattributedResponse = true;
        if (owned is null || Text(payload, "response_id") is not { } response ||
            !payload.TryGetProperty("usage", out var usage) || Number(usage, "total_tokens") is not { } last ||
            !payload.TryGetProperty("thread_token_usage", out var threadUsage) ||
            Number(threadUsage, "total_tokens") is not { } total || total < last)
        {
            MarkMissing(day, firstDay);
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
            if (total < previous) MarkMissing(day, firstDay);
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
        // A missing timestamp prevents dating the response, but its valid total
        // still establishes the baseline for the next one.
        if (day is null || baseline != previous || duplicate)
        {
            MarkMissing(day, firstDay);
            return;
        }
        Add(day.Value, usage, last, Text(payload, "model"));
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
        // An anonymous native record cannot prove a charge. Its delayed
        // snapshot has no stronger attribution than the response itself.
        if (_unattributedResponse) return;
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
        var malformed = false;
        var values = new UsageBreakdown(total, Counter("input_tokens"),
            Counter("cached_input_tokens"), Counter("cache_write_input_tokens"),
            Counter("output_tokens"), Counter("reasoning_output_tokens"));
        if (values is { Input: 0, Output: 0 }) return; // Locally recomputed context estimate.
        if (malformed || values.Validated() != values)
        {
            MarkMissing(day);
            model = null;
        }
        Days[day] = Days.GetValueOrDefault(day).Add(TokenSourceProfile.Codex.Analyze(values, model));

        long? Counter(string key)
        {
            var value = Number(usage, key);
            if (value is null && usage.TryGetProperty(key, out var raw) && raw.ValueKind != JsonValueKind.Null)
                malformed = true;
            return value;
        }
    }

    internal void MarkMissing(DateOnly? day, DateOnly firstDay)
    {
        if (day is null) UndatedGap = true;
        else if (day >= firstDay) MarkMissing(day.Value);
    }

    private void MarkMissing(DateOnly day)
    {
        if (!_missingThrough.HasValue || _missingThrough < day) _missingThrough = day;
    }

    // Parse the envelope only. A malformed message mentioning a usage event
    // in its text is not itself a missing usage observation.
    internal void ObserveDamagedLine(ReadOnlySpan<byte> line, DateOnly firstDay, TimeZoneInfo localZone)
    {
        var prefix = line[..Math.Min(256, line.Length)];
        if (!IsRelevant(prefix) && prefix.IndexOf("\"token_count\""u8) < 0) return;
        DateOnly? day = null;
        var response = false;
        var message = false;
        var payload = false;
        var count = false;
        try
        {
            var reader = new Utf8JsonReader(line, isFinalBlock: false, state: default);
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                if (reader.CurrentDepth == 2 && payload && reader.ValueTextEquals("type"u8))
                {
                    count = reader.Read() && reader.TokenType == JsonTokenType.String &&
                        reader.ValueTextEquals("token_count"u8);
                    continue;
                }
                if (reader.CurrentDepth != 1) continue;
                payload = reader.ValueTextEquals("payload"u8);
                if (reader.ValueTextEquals("timestamp"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.String) continue;
                    try
                    {
                        if (reader.TryGetDateTimeOffset(out var timestamp))
                            day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timestamp, localZone).DateTime);
                    }
                    catch (InvalidOperationException)
                    {
                        // Invalid escapes in the date must not hide a later event type.
                    }
                    continue;
                }
                if (reader.ValueTextEquals("type"u8) && reader.Read() && reader.TokenType == JsonTokenType.String)
                {
                    message = reader.ValueTextEquals("event_msg"u8);
                    response = reader.ValueTextEquals("token_usage_record"u8);
                    if (message || reader.ValueTextEquals("turn_context"u8)) _contextModel = null;
                    if (!message && !response) return;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Use the fields verified before the damaged portion.
        }
        if (response || message && count) MarkMissing(day, firstDay);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? Bounded(value.TextOrNull()) : null;

    private static string? Bounded(string? text) =>
        text is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static long? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0 ? number : null;
}
