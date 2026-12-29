using System.Buffers;
using System.Text.Json;

namespace StellaTide.Infrastructure.Codex;

// Forks can copy both legacy snapshots and native responses before the new
// thread starts. Both token modules need this boundary, even without pricing.
internal sealed class CodexRolloutOwnership(bool? inherited = null)
{
    private string? _owner;

    // null also covers legacy logs without a session header.
    internal bool? Inherited { get; private set; } = inherited;

    internal bool IsRelevant(ReadOnlySpan<byte> prefix) => _owner is null
        ? prefix.IndexOf("\"session_meta\""u8) >= 0
        : prefix.IndexOf("\"thread_settings_applied\""u8) >= 0 || prefix.IndexOf("\"token_usage_record\""u8) >= 0;

    internal void ReadHeader(JsonElement payload)
    {
        if (_owner is not null) return;
        _owner = Id(payload, "id");
        if (_owner is not null)
            Inherited = Id(payload, "forked_from_id") != null || Id(payload, "parent_thread_id") != null;
    }

    internal bool? ObserveThread(JsonElement payload) => ObserveThread(Id(payload, "thread_id"));

    private bool? ObserveThread(string? thread)
    {
        if (_owner is null || thread is null) return null;
        var owned = thread == _owner;
        Inherited = !owned;
        return owned;
    }

    // An explicit but unverifiable ID can still supply a legacy chart total
    // outside a copied prefix, but cannot establish a request for pricing.
    internal bool? OwnsSnapshot(JsonElement payload)
    {
        if (!payload.TryGetProperty("thread_id", out var thread) || thread.ValueKind == JsonValueKind.Null)
            return Inherited != true;
        if (_owner is not null && Bounded(thread.TextOrNull()) is { } id) return id == _owner;
        return Inherited == true ? false : null;
    }

    // Only the inherited flag is cached. On the first append after restart,
    // recover the ID in memory from the validated header. A nonstandard header
    // outside the bounded prefix requires an ordinary, budgeted rebuild.
    internal bool RestoreForAppend(Stream stream, long position, int maximum)
    {
        if (_owner is not null || Inherited is null) return true;
        var saved = Inherited;
        var length = (int)Math.Min(position, maximum);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var bytes = buffer.AsSpan(0, length);
            stream.Position = 0;
            stream.ReadExactly(bytes);
            var newline = bytes.IndexOf((byte)'\n');
            ObservePrefix(newline < 0 ? bytes : bytes[..newline]);
            Inherited = saved;
            return _owner is not null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    // Large headers and settings can contain instructions after the IDs.
    // Read only the bounded prefix and report a verified settings transition.
    internal bool? ObservePrefix(ReadOnlySpan<byte> line)
    {
        var header = _owner is null;
        var marker = header ? "\"session_meta\""u8 : "\"thread_settings_applied\""u8;
        if (line[..Math.Min(256, line.Length)].IndexOf(marker) < 0) return null;
        try
        {
            var reader = new Utf8JsonReader(line, isFinalBlock: false, state: default);
            var expectedType = false;
            var payload = false;
            var fork = false;
            var settings = false;
            string? thread = null;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                if (reader.CurrentDepth == 1)
                {
                    payload = reader.ValueTextEquals("payload"u8);
                    if (!reader.ValueTextEquals("type"u8)) continue;
                    if (!reader.Read() || reader.TokenType != JsonTokenType.String ||
                        !reader.ValueTextEquals(header ? "session_meta"u8 : "event_msg"u8)) return null;
                    expectedType = true;
                    continue;
                }
                if (!payload || reader.CurrentDepth != 2) continue;
                if (!header && reader.ValueTextEquals("type"u8))
                {
                    settings = reader.Read() && reader.TokenType == JsonTokenType.String &&
                        reader.ValueTextEquals("thread_settings_applied"u8);
                    continue;
                }
                var id = reader.ValueTextEquals(header ? "id"u8 : "thread_id"u8);
                if (!id && (!header || !reader.ValueTextEquals("forked_from_id"u8) &&
                    !reader.ValueTextEquals("parent_thread_id"u8))) continue;
                if (!reader.Read() || reader.TokenType != JsonTokenType.String ||
                    Bounded(reader.GetString()) is not { } value) continue;
                if (id) thread = value;
                else fork = true;
            }
            if (!expectedType || thread is null) return null;
            if (!header) return settings ? ObserveThread(thread) : null;
            _owner = thread;
            Inherited = fork;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Damaged metadata cannot establish ownership.
        }
        return null;
    }

    private static string? Id(JsonElement payload, string key) =>
        payload.TryGetProperty(key, out var value) ? Bounded(value.TextOrNull()) : null;

    private static string? Bounded(string? value) =>
        value is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(value) ? value : null;
}
