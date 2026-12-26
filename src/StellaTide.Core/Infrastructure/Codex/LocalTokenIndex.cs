using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Codex;

// One index per rollout. The host owns file discovery, identity checks and
// the stream. Only the indexed prefix and cumulative counter are sampled.
internal sealed class LocalTokenIndex
{
    public const int ReadBufferSize = 64 * 1024;
    public const int ScanByteLimit = 128 * 1024 * 1024;
    public const int RolloutByteLimit = 16 * 1024 * 1024;
    private const int SampleSize = 256;
    public const int FullySampledLength = 3 * SampleSize;
    private const int MaximumEventBytes = 16 * 1024;

    private ArrayBufferWriter<byte>? _pending;
    private bool _skipLine;
    private long _previousTotal;
    private byte[]? _restoredBaseline;

    public LocalTokenIndex() { }

    // A completed prefix can be restored without retaining the lifetime token count.
    public LocalTokenIndex(long position, byte[] fingerprint, byte[] baseline)
    {
        Position = position;
        Fingerprint = fingerprint;
        _restoredBaseline = baseline;
    }

    public Dictionary<DateOnly, long> DailyTokens { get; } = new();
    public long Position { get; private set; }
    public byte[]? Fingerprint { get; private set; }
    public byte[] Baseline => _restoredBaseline ?? HashBaseline(_previousTotal);
    public bool HasPartialLine => _skipLine || _pending is { WrittenCount: > 0 };

    public bool MatchesPrefix(Stream stream) =>
        Position == 0 || Fingerprint is not null && stream.Length >= Position &&
        Sample(stream).AsSpan().SequenceEqual(Fingerprint);

    // Only read from an opened, validated file. A partial read without a
    // successful sample leaves no resumable boundary. Position still counts
    // those bytes against the host's scan budget.
    public int Read(
        Stream stream, DateOnly firstDay, TimeZoneInfo localZone, byte[] buffer,
        int budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var consumed = 0;
        budget = Math.Min(budget, RolloutByteLimit);
        stream.Position = Position;
        while (consumed < budget)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, 0, Math.Min(buffer.Length, budget - consumed));
            if (read == 0)
            {
                break;
            }
            IndexChunk(buffer.AsMemory(0, read), firstDay, localZone);
            consumed += read;
        }
        if (_pending is { WrittenCount: 0 })
        {
            _pending = null;
        }
        Fingerprint = Sample(stream);
        return consumed;
    }

    public void Prune(DateOnly firstDay)
    {
        foreach (var expired in DailyTokens.Keys.Where(day => day < firstDay).ToArray())
        {
            DailyTokens.Remove(expired);
        }
    }

    public static IReadOnlyList<DailyTokenUsage> Summarize(
        IEnumerable<LocalTokenIndex> indexes, DateOnly firstDay, DateOnly lastDay)
    {
        var totals = new SortedDictionary<DateOnly, long>();
        foreach (var index in indexes)
        {
            foreach (var (day, tokens) in index.DailyTokens)
            {
                if (day >= firstDay && day <= lastDay)
                {
                    totals[day] = AddTokens(totals.GetValueOrDefault(day), tokens);
                }
            }
        }
        return totals.Select(total => new DailyTokenUsage(total.Key, total.Value)).ToArray();
    }

    // Check the already indexed prefix, including the old EOF if the log has grown.
    private byte[] Sample(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[FullySampledLength];
        stream.Position = 0;
        if (Position <= bytes.Length)
        {
            stream.ReadExactly(bytes[..(int)Position]);
            return SHA256.HashData(bytes[..(int)Position]);
        }
        stream.ReadExactly(bytes[..SampleSize]);
        stream.Position = (Position - SampleSize) / 2;
        stream.ReadExactly(bytes[SampleSize..(2 * SampleSize)]);
        stream.Position = Position - SampleSize;
        stream.ReadExactly(bytes[(2 * SampleSize)..]);
        return SHA256.HashData(bytes);
    }

    public void Reset()
    {
        Position = 0;
        _pending?.Clear();
        _skipLine = false;
        _previousTotal = 0;
        _restoredBaseline = null;
        Fingerprint = null;
        DailyTokens.Clear();
    }

    private void IndexChunk(ReadOnlyMemory<byte> chunk, DateOnly firstDay, TimeZoneInfo localZone)
    {
        Position += chunk.Length;
        Fingerprint = null;
        while (!chunk.IsEmpty)
        {
            var newline = chunk.Span.IndexOf((byte)'\n');
            if (newline < 0)
            {
                SavePending(chunk.Span);
                return;
            }

            var line = chunk[..newline];
            if (!_skipLine && _pending is not { WrittenCount: > 0 })
            {
                IndexLine(line, firstDay, localZone);
            }
            else
            {
                SavePending(line.Span);
                if (!_skipLine && _pending is not null)
                {
                    IndexLine(_pending.WrittenMemory, firstDay, localZone);
                }
            }

            _pending?.Clear();
            _skipLine = false;
            chunk = chunk[(newline + 1)..];
        }
    }

    private void SavePending(ReadOnlySpan<byte> fragment)
    {
        if (_skipLine)
        {
            return;
        }
        if ((_pending?.WrittenCount ?? 0) + fragment.Length > MaximumEventBytes)
        {
            _pending?.Clear();
            _skipLine = true;
            return;
        }
        (_pending ??= new ArrayBufferWriter<byte>()).Write(fragment);
    }

    private void IndexLine(ReadOnlyMemory<byte> line, DateOnly firstDay, TimeZoneInfo localZone)
    {
        if (line.Length > MaximumEventBytes ||
            !TryReadUsage(line, out var timestamp, out var total, out var last, out var isContextEstimate))
        {
            return;
        }

        // Duplicate snapshots keep the same total. A first or reset snapshot can include inherited history.
        // For the first event after restart, validate the delta without persisting a
        // lifetime counter that may include inherited usage outside the 28-day window.
        var isIncrement = _restoredBaseline is null
            ? total - _previousTotal == last
            : total >= last && HashBaseline(total - last).AsSpan().SequenceEqual(_restoredBaseline);
        _restoredBaseline = null;
        _previousTotal = total;
        if (isContextEstimate || last == 0 || !isIncrement)
        {
            return;
        }

        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timestamp, localZone).DateTime);
        if (day >= firstDay)
        {
            DailyTokens[day] = AddTokens(DailyTokens.GetValueOrDefault(day), last);
        }
    }

    private static byte[] HashBaseline(long total) => SHA256.HashData(BitConverter.GetBytes(total));

    private static long AddTokens(long total, long tokens) => Math.Min(total, long.MaxValue - tokens) + tokens;

    private static bool TryReadUsage(
        ReadOnlyMemory<byte> line,
        out DateTimeOffset timestamp,
        out long total,
        out long last,
        out bool isContextEstimate)
    {
        timestamp = default;
        total = last = 0;
        isContextEstimate = false;
        if (line.Span[..Math.Min(line.Length, 256)].IndexOf("\"token_count\""u8) < 0)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!IsType(root, "event_msg") ||
                !root.TryGetProperty("timestamp", out var time) ||
                time.ValueKind != JsonValueKind.String || !time.TryGetDateTimeOffset(out timestamp) ||
                !root.TryGetProperty("payload", out var payload) || !IsType(payload, "token_count") ||
                !GetObject(payload, "info", out var info) ||
                !GetObject(info, "total_token_usage", out var cumulative) ||
                !GetObject(info, "last_token_usage", out var latest) ||
                !TryReadNumber(cumulative, "total_tokens", out total) ||
                !TryReadNumber(latest, "total_tokens", out last))
            {
                return false;
            }

            // Codex can synthesize a context-window total without provider token counts.
            isContextEstimate = TryReadNumber(info, "model_context_window", out var contextWindow) &&
                contextWindow > 0 && total == contextWindow &&
                !HasTokens(cumulative, "input_tokens") && !HasTokens(cumulative, "output_tokens") &&
                (!info.TryGetProperty("last_usage_includes_reasoning", out var reasoning) ||
                 reasoning.ValueKind == JsonValueKind.Null);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsType(JsonElement element, string type) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty("type", out var value) &&
        value.ValueKind == JsonValueKind.String && value.ValueEquals(type);

    private static bool GetObject(JsonElement element, string name, out JsonElement value) =>
        element.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;

    private static bool TryReadNumber(JsonElement element, string name, out long number)
    {
        number = 0;
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out number) && number >= 0;
    }

    private static bool HasTokens(JsonElement element, string name) =>
        TryReadNumber(element, name, out var value) && value > 0;
}
