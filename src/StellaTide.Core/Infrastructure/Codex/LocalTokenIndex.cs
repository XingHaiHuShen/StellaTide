using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Codex;

// One index per rollout. The host owns file discovery, identity checks and
// the stream. Only the indexed prefix and cumulative counter are sampled.
internal sealed class LocalTokenIndex
{
    public const int ReadBufferSize = 64 * 1024;
    public const int ScanByteLimit = 128 * 1024 * 1024;
    public const int RolloutByteLimit = 16 * 1024 * 1024;
    public const int FullySampledLength = TokenLogSample.FullCoverage;
    private const int MaximumEventBytes = 16 * 1024;
    private const int RecentSnapshotLimit = 8;

    private ArrayBufferWriter<byte>? _pending;
    private bool _skipLine;
    private long _previousTotal;
    private byte[]? _restoredBaseline;
    private bool _restoredContext;
    private Queue<Snapshot>? _recentSnapshots;
    private long _lastSnapshotTime;
    private CodexRolloutOwnership _ownership;
    private CodexUsageAnalysisIndex? _analysis;

    private readonly record struct Snapshot(long Time, long Total, long Last, int Content);

    public LocalTokenIndex(bool collectAnalysis = false)
    {
        _ownership = new();
        if (collectAnalysis) _analysis = new();
    }

    // A completed prefix can be restored without retaining the lifetime token count.
    public LocalTokenIndex(long position, byte[] fingerprint, byte[] baseline, bool? inherited = null)
    {
        Position = position;
        Fingerprint = fingerprint;
        _restoredBaseline = baseline;
        _ownership = new(inherited);
    }

    public Dictionary<DateOnly, long> DailyTokens { get; } = new();
    public long Position { get; private set; }
    public byte[]? Fingerprint { get; private set; }
    public byte[] Baseline => _restoredBaseline ?? HashBaseline(_previousTotal);
    internal bool? Inherited => _ownership.Inherited;
    public bool HasPartialLine => _skipLine || _pending is { WrittenCount: > 0 };
    public bool AnalysisIncomplete => _analysis?.Gaps?.Any == true;
    internal DateOnly LastIndexedDay
    {
        get
        {
            var last = DailyTokens.Keys.DefaultIfEmpty().Max();
            return _analysis?.LastDay is { } latest && latest > last ? latest : last;
        }
    }

    // Daily counts and the scan cursor remain useful when only Token Activity is enabled.
    public void ClearAnalysis() => _analysis = null;

    // A cancelled read can advance the cursor without finishing its prefix sample.
    internal bool IsCompleteAt(long length) => Position == length && Fingerprint is not null;

    internal static UsageAnalysisSnapshot AnalysisSnapshot(IEnumerable<LocalTokenIndex> indexes,
        DateOnly firstDay, DateOnly lastDay, bool scanning)
    {
        var days = SummarizeAnalysis(indexes, firstDay, lastDay);
        var globalGap = scanning || indexes.Any(index => index.HasPartialLine || index._analysis?.Gaps?.Undated == true);
        var missing = globalGap ? null : indexes.Max(index => index._analysis?.Gaps?.LatestInRange(firstDay, lastDay));
        if (!globalGap)
        {
            // Valid per-file totals can still overflow when merged across rollouts.
            foreach (var day in days)
                if (day.Totals.Total is null && (!missing.HasValue || day.Date > missing)) missing = day.Date;
        }
        return new(QuotaSource.Codex, UsageAnalysisScope.Local, lastDay, days,
            globalGap || missing.HasValue, missing);
    }

    public bool MatchesPrefix(Stream stream) =>
        Position == 0 || Fingerprint is not null && stream.Length >= Position &&
        TokenLogSample.Compute(stream, Position).AsSpan().SequenceEqual(Fingerprint) &&
        (stream.Length == Position || _restoredBaseline is null || _restoredContext || RestoreForAppend(stream));

    // Only the first append needs the header and recent snapshots. Share one
    // bounded read allowance. A late owner ID takes priority over replay evidence.
    private bool RestoreForAppend(Stream stream)
    {
        var length = (int)Math.Min(Position, MaximumEventBytes);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var bytes = buffer.AsMemory(0, length);
            var head = Position == length ? length : Inherited is null ? 0 : 1024;
            stream.Position = 0;
            stream.ReadExactly(bytes.Span[..head]);
            while (!_ownership.RestoreHeader(bytes.Span[..head]))
            {
                if (head == length || bytes.Span[..head].Contains((byte)'\n')) return false;
                var next = Math.Min(length, head * 2);
                stream.ReadExactly(bytes.Span[head..next]);
                head = next;
            }

            if (Position > length)
            {
                bytes = bytes[head..];
                stream.Position = Position - bytes.Length;
                stream.ReadExactly(bytes.Span);
                // The start of the tail may be inside an arbitrary JSON record.
                var newline = bytes.Span.IndexOf((byte)'\n');
                bytes = newline < 0 ? default : bytes[(newline + 1)..];
            }
            if (!bytes.IsEmpty)
            {
                // Parse only the old boundary. Never replace the chart, counter
                // or thread ownership with state inferred from a partial log.
                var tail = new LocalTokenIndex();
                tail.IndexChunk(bytes, DateOnly.MaxValue, TimeZoneInfo.Utc);
                if (tail.Baseline.AsSpan().SequenceEqual(_restoredBaseline))
                {
                    _recentSnapshots = tail._recentSnapshots;
                    _lastSnapshotTime = tail._lastSnapshotTime;
                }
            }
            _restoredContext = true;
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    // Only a completed chart for the same file can stand in during a detail rebuild.
    // Check its longer prefix too. Validating the detail cursor alone misses edits
    // between that cursor and the end of the original chart.
    internal bool CanRetainChart(LocalTokenIndex chart, Stream stream) =>
        Position < chart.Position && chart.MatchesPrefix(stream);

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
        Fingerprint = TokenLogSample.Compute(stream, Position);
        return consumed;
    }

    public void Prune(DateOnly firstDay)
    {
        _analysis?.Prune(firstDay);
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

    public static IReadOnlyList<DailyUsageAnalysis> SummarizeAnalysis(
        IEnumerable<LocalTokenIndex> indexes, DateOnly firstDay, DateOnly lastDay)
    {
        var totals = new SortedDictionary<DateOnly, UsageTotals>();
        foreach (var index in indexes)
        {
            if (index._analysis is not { } analysis) continue;
            foreach (var (day, usage) in analysis.Days)
            {
                if (day >= firstDay && day <= lastDay)
                {
                    totals[day] = totals.GetValueOrDefault(day).Add(usage);
                }
            }
        }
        return totals.Select(total => new DailyUsageAnalysis(total.Key, total.Value)).ToArray();
    }

    public void Reset()
    {
        Position = 0;
        _pending?.Clear();
        _skipLine = false;
        _previousTotal = 0;
        _restoredBaseline = null;
        _restoredContext = false;
        _recentSnapshots = null;
        _lastSnapshotTime = 0;
        _ownership = new();
        Fingerprint = null;
        DailyTokens.Clear();
        if (_analysis is not null) _analysis = new();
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
                SavePending(chunk.Span, firstDay, localZone);
                return;
            }

            var line = chunk[..newline];
            if (!_skipLine && _pending is not { WrittenCount: > 0 })
            {
                IndexLine(line, firstDay, localZone);
            }
            else
            {
                SavePending(line.Span, firstDay, localZone);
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

    private void SavePending(ReadOnlySpan<byte> fragment, DateOnly firstDay, TimeZoneInfo localZone)
    {
        if (_skipLine)
        {
            return;
        }
        if ((_pending?.WrittenCount ?? 0) + fragment.Length > MaximumEventBytes)
        {
            if (_pending is { WrittenCount: > 0 })
            {
                _pending.Write(fragment[..(MaximumEventBytes - _pending.WrittenCount)]);
                ObserveOversize(_pending.WrittenSpan, firstDay, localZone);
            }
            else
            {
                ObserveOversize(fragment[..MaximumEventBytes], firstDay, localZone);
            }
            _pending?.Clear();
            _skipLine = true;
            return;
        }
        (_pending ??= new ArrayBufferWriter<byte>()).Write(fragment);
    }

    private void ObserveOversize(ReadOnlySpan<byte> line, DateOnly firstDay, TimeZoneInfo localZone)
    {
        var inherited = Inherited;
        if (_ownership.ObservePrefix(line) is { } owned)
            _analysis?.ObserveSettings(inherited == true || !owned);
        else
            _analysis?.ObserveDamagedLine(line, firstDay, localZone);
    }

    private void IndexLine(ReadOnlyMemory<byte> line, DateOnly firstDay, TimeZoneInfo localZone)
    {
        if (line.Length > MaximumEventBytes)
        {
            ObserveOversize(line.Span[..MaximumEventBytes], firstDay, localZone);
            return;
        }

        var prefix = line.Span[..Math.Min(line.Length, 256)];
        var count = prefix.IndexOf("\"token_count\""u8) >= 0;
        if (!count && !_ownership.IsRelevant(prefix) && (_analysis is null || !_analysis.IsRelevant(prefix))) return;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !GetObject(root, "payload", out var payload))
            {
                _analysis?.ObserveDamagedLine(line.Span, firstDay, localZone);
                return;
            }
            if (IsType(root, "session_meta"))
            {
                _ownership.ReadHeader(payload);
            }
            else if (IsType(root, "token_usage_record"))
            {
                var owned = _ownership.ObserveThread(payload);
                _analysis?.ObserveResponse(payload, owned, _previousTotal, LocalDay(root, localZone), firstDay);
            }
            else if (IsType(root, "event_msg") && IsType(payload, "thread_settings_applied"))
            {
                var inherited = Inherited;
                if (_ownership.ObserveThread(payload) is { } owned)
                    _analysis?.ObserveSettings(inherited == true || !owned);
            }
            else if (count && IsType(root, "event_msg") && IsType(payload, "token_count"))
            {
                IndexSnapshot(root, payload, line.Span, firstDay, localZone);
            }
            else
            {
                _analysis?.ObserveContext(root, payload);
            }
        }
        // Property lookup and ValueEquals decode escapes lazily. A lone
        // surrogate can fail here even after JsonDocument.Parse succeeded.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            _analysis?.ObserveDamagedLine(line.Span, firstDay, localZone);
        }
    }

    private void IndexSnapshot(JsonElement root, JsonElement payload, ReadOnlySpan<byte> line,
        DateOnly firstDay, TimeZoneInfo localZone)
    {
        // Rate-limit-only notifications have no usage to count.
        if (!payload.TryGetProperty("info", out var info) || info.ValueKind == JsonValueKind.Null) return;
        if (info.ValueKind != JsonValueKind.Object ||
            !GetObject(info, "total_token_usage", out var cumulative) ||
            !GetObject(info, "last_token_usage", out var latest) ||
            !TryReadNumber(cumulative, "total_tokens", out var total) ||
            !TryReadNumber(latest, "total_tokens", out var last))
        {
            if (_analysis != null && _ownership.OwnsSnapshot(payload) != false)
                _analysis.MarkMissing(LocalDay(root, localZone), firstDay);
            return;
        }

        // Codex can synthesize a context-window total without provider token counts.
        var isContextEstimate = TryReadNumber(info, "model_context_window", out var contextWindow) &&
            contextWindow > 0 && total == contextWindow &&
            !HasTokens(cumulative, "input_tokens") && !HasTokens(cumulative, "output_tokens") &&
            (!info.TryGetProperty("last_usage_includes_reasoning", out var reasoning) ||
             reasoning.ValueKind == JsonValueKind.Null);

        var timestamp = Timestamp(root);
        var uncertainReset = timestamp?.UtcTicks <= _lastSnapshotTime && total < _previousTotal;
        if (!isContextEstimate && last > 0 && timestamp is { } time && IsReplay(time.UtcTicks, total, last, line))
            return;

        // Duplicate snapshots keep the same total. A first or reset snapshot can include inherited history.
        // For the first event after restart, validate the delta without persisting a
        // lifetime counter that may include inherited usage outside the 28-day window.
        var isIncrement = _restoredBaseline is null
            ? total - _previousTotal == last
            : total >= last && HashBaseline(total - last).AsSpan().SequenceEqual(_restoredBaseline);
        var gap = _analysis is not null && total != _previousTotal && !isIncrement;
        _restoredBaseline = null;
        _previousTotal = total;
        if (isContextEstimate || last == 0 || (!isIncrement && !gap)) return;
        var owned = _ownership.OwnsSnapshot(payload);
        if (owned == false) return;

        if (LocalDay(timestamp, localZone) is not { } day)
        {
            _analysis?.MarkMissing(null, firstDay);
        }
        else if (day >= firstDay)
        {
            if (isIncrement) DailyTokens[day] = AddTokens(DailyTokens.GetValueOrDefault(day), last);
            if (owned is null || uncertainReset) _analysis?.MarkMissing(day, firstDay);
            if (owned == true) _analysis?.ObserveSnapshot(payload, latest, day, last, total, isIncrement);
        }
    }

    // Never rewind the baseline for an exact, older snapshot. An equal count
    // with a new timestamp can be a legitimate reset and must still advance it.
    private bool IsReplay(long time, long total, long last, ReadOnlySpan<byte> line)
    {
        var hash = new HashCode();
        hash.AddBytes(line);
        var snapshot = new Snapshot(time, total, last, hash.ToHashCode());
        _recentSnapshots ??= new(RecentSnapshotLimit);
        if (_recentSnapshots.Contains(snapshot))
        {
            if (time > _lastSnapshotTime)
            {
                // A replay can start before the restored tail. Once it reaches
                // an exact known snapshot, resume there without billing it twice.
                _previousTotal = total;
                _restoredBaseline = null;
                _lastSnapshotTime = time;
                return true;
            }
            return time < _lastSnapshotTime;
        }
        _lastSnapshotTime = time;
        if (_recentSnapshots.Count == RecentSnapshotLimit) _recentSnapshots.Dequeue();
        _recentSnapshots.Enqueue(snapshot);
        return false;
    }

    private static DateOnly? LocalDay(JsonElement root, TimeZoneInfo zone) => LocalDay(Timestamp(root), zone);

    private static DateOnly? LocalDay(DateTimeOffset? timestamp, TimeZoneInfo zone) =>
        timestamp is { } time ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, zone).DateTime) : null;

    private static DateTimeOffset? Timestamp(JsonElement root)
    {
        if (!root.TryGetProperty("timestamp", out var time) || time.ValueKind != JsonValueKind.String) return null;
        try
        {
            return time.TryGetDateTimeOffset(out var timestamp) ? timestamp : null;
        }
        catch (InvalidOperationException)
        {
            // Keep the valid counter even if the timestamp has invalid escapes.
            return null;
        }
    }

    private static byte[] HashBaseline(long total) => SHA256.HashData(BitConverter.GetBytes(total));

    private static long AddTokens(long total, long tokens) => Math.Min(total, long.MaxValue - tokens) + tokens;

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
