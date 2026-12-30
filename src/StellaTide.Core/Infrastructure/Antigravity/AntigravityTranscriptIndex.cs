using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Antigravity;

// Each index belongs to one openable transcript. The caller owns path and file identity checks.
internal sealed class AntigravityTranscriptIndex(bool collectAnalysis = false)
{
    internal const int ReadBufferSize = 64 * 1024;
    internal const int FullPrefixLimit = 16 * 1024;
    internal const int RolloutByteLimit = 16 * 1024 * 1024;
    internal const int ScanByteLimit = 128 * 1024 * 1024;
    private const int MaximumLineBytes = 256 * 1024;
    internal const int MinimumReadBudget = MaximumLineBytes + 1;
    private const int LinesPerPass = 32_768;
    private const int MaximumSteps = 65_536;
    private const int MaximumModelBytes = 128;

    private readonly Dictionary<StepKey, Step> _steps = new();
    private Analysis? _analysis = collectAnalysis ? new() : null;
    private long? _unfinishedStart;
    private bool _skipping;
    private byte[]? _sample;
    private UsageAnalysisGaps? _gaps;
    private int _corrections;

    // No global response ID is exposed. Forks can reproduce a whole prefix with the
    // same step numbers and timestamps. Keep the same lightweight key in both modes.
    private readonly record struct StepKey(long Number, long CreatedUtcTicks);
    private readonly record struct Step(DateOnly Day, long Total, ulong Fingerprint);

    private sealed class Analysis
    {
        internal readonly Dictionary<StepKey, UsageTotals> Samples = new();
        internal readonly Dictionary<long, DateOnly> FirstDays = new();
        internal HashSet<StepKey>? InvalidWrites;

        // Each distinct reuse makes the later day uncertain. An out-of-order
        // future timestamp must not hide a second use inside the current window.
        internal DateOnly? TrackDay(long number, DateOnly day)
        {
            if (FirstDays.TryAdd(number, day)) return null;
            var first = FirstDays[number];
            if (day >= first) return day;
            FirstDays[number] = day;
            return first;
        }
    }

    internal long Position { get; private set; }
    internal bool HasPartialLine => _unfinishedStart.HasValue || _skipping;
    internal bool IsIncomplete => _gaps?.Any == true;
    internal DateOnly LastIndexedDay { get; private set; }

    // During a read, steps can only be added or have a count or price invalidated.
    // Gaps and a split line can change coverage even when no count changes.
    private (int Steps, int Corrections, int MissingDays, bool UndatedGap, bool PartialLine) SummaryState =>
        (_steps.Count, _corrections, _gaps?.Count ?? 0, _gaps?.Undated == true, HasPartialLine);

    internal void ClearAnalysis() => _analysis = null;

    // For a small transcript a single read can both check the whole old
    // prefix and supply new rows. Large prefixes keep the three-sample cap.
    internal int PrefixBytes => Position > FullPrefixLimit ? TokenLogSample.FullCoverage : (int)Position;

    internal bool MatchesPrefix(Stream stream, byte[]? buffer = null, int buffered = 0) =>
        Position == 0 || _sample is not null && (buffered == 0 ? stream.Length : buffered) >= Position &&
        Sample(stream, buffer, buffered).AsSpan().SequenceEqual(_sample);

    private byte[] Sample(Stream stream, byte[]? buffer, int buffered)
    {
        if (Position > FullPrefixLimit) return TokenLogSample.Compute(stream, Position);
        var size = (int)Position;
        if (buffered >= size) return SHA256.HashData(buffer.AsSpan(0, size));
        // Crossing the limit, a line-limited pass or a concurrent append can
        // still require a full check of a previously small prefix.
        var bytes = buffer?.Length >= size ? buffer : new byte[size];
        var prefix = bytes.AsSpan(0, size);
        try
        {
            stream.Position = 0;
            stream.ReadExactly(prefix);
            return SHA256.HashData(prefix);
        }
        finally
        {
            prefix.Clear();
        }
    }

    internal void Reset()
    {
        _steps.Clear();
        if (_analysis is not null) _analysis = new();
        Position = 0;
        _unfinishedStart = null;
        _skipping = false;
        _sample = null;
        _gaps = null;
        _corrections = 0;
        LastIndexedDay = default;
    }

    internal void Prune(DateOnly firstDay)
    {
        var previousCount = _steps.Count;
        foreach (var (key, step) in _steps)
        {
            if (step.Day >= firstDay) continue;
            _steps.Remove(key);
            _analysis?.Samples.Remove(key);
            _analysis?.InvalidWrites?.Remove(key);
        }
        if (_steps.Count != previousCount && _analysis is not null)
        {
            _analysis.FirstDays.Clear();
            foreach (var (key, step) in _steps) _analysis.TrackDay(key.Number, step.Day);
        }
        _gaps?.Prune(firstDay);
        if (LastIndexedDay < firstDay) LastIndexedDay = default;
    }

    // Keep the observed EOF, but only a byte offset for a split line. The next scan
    // rereads that line within its budget. No transcript bytes survive this call.
    internal (int Consumed, bool SummaryChanged) Read(Stream stream, DateOnly firstDay, TimeZoneInfo zone,
        byte[] buffer, int remaining, CancellationToken token, int buffered = 0)
    {
        byte[]? lineBuffer = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var start = _unfinishedStart ?? Position;
            var budget = Math.Min(remaining, RolloutByteLimit);
            if (budget <= Position - start || (buffered == 0 ? stream.Length : buffered) == Position) return default;
            var before = SummaryState;
            if (buffered == 0) stream.Position = start;
            _sample = null;
            _unfinishedStart = null;
            var consumed = 0;
            var lines = 0;
            var pending = 0;
            var cursor = start;
            while (consumed < budget && lines < LinesPerPass)
            {
                token.ThrowIfCancellationRequested();
                var offset = buffered == 0 ? 0 : (int)start + consumed;
                var count = buffered == 0
                    ? stream.Read(buffer, 0, Math.Min(buffer.Length, budget - consumed))
                    : Math.Min(buffered - offset, budget - consumed);
                if (count == 0) break;
                consumed += count;
                Position = start + consumed;
                var chunk = buffer.AsSpan(offset, count);
                while (!chunk.IsEmpty && lines < LinesPerPass)
                {
                    var end = chunk.IndexOf((byte)'\n');
                    var part = end < 0 ? chunk : chunk[..end];
                    cursor += part.Length;
                    if (!_skipping && part.Length > MaximumLineBytes - pending)
                    {
                        // An oversized tool result is not a gap in model usage. Consult only
                        // the available header to classify it, never count a truncated record.
                        var prefix = pending != 0 ? lineBuffer.AsSpan(0, pending) : part[..MaximumLineBytes];
                        Observe(prefix, firstDay, zone, oversized: true);
                        _skipping = true;
                    }
                    if (!_skipping)
                    {
                        if (pending == 0 && end >= 0)
                        {
                            Observe(part, firstDay, zone);
                        }
                        else
                        {
                            lineBuffer ??= ArrayPool<byte>.Shared.Rent(MaximumLineBytes);
                            part.CopyTo(lineBuffer.AsSpan(pending));
                            pending += part.Length;
                            if (end >= 0) Observe(lineBuffer.AsSpan(0, pending), firstDay, zone);
                        }
                    }
                    if (end < 0) break;
                    if (pending != 0) lineBuffer.AsSpan(0, pending).Clear();
                    pending = 0;
                    _skipping = false;
                    cursor++;
                    lines++;
                    chunk = chunk[(end + 1)..];
                }
            }
            // Read-ahead at the line limit still counts against the host's scan budget.
            Position = cursor;
            if (pending != 0 && !_skipping) _unfinishedStart = cursor - pending;
            _sample = Sample(stream, buffer, buffered);
            return (consumed, SummaryState != before);
        }
        finally
        {
            Array.Clear(buffer);
            if (lineBuffer is not null) ArrayPool<byte>.Shared.Return(lineBuffer, clearArray: true);
        }
    }

    internal static UsageAnalysisSnapshot Summarize(IEnumerable<AntigravityTranscriptIndex> indexes,
        DateOnly firstDay, DateOnly lastDay, CancellationToken token = default) =>
        SummarizeUsage(indexes, firstDay, lastDay, includeActivity: false, includeAnalysis: true, token).Analysis!;

    internal static LocalTokenReading SummarizeUsage(IEnumerable<AntigravityTranscriptIndex> indexes,
        DateOnly firstDay, DateOnly lastDay, bool includeActivity, bool includeAnalysis, CancellationToken token = default) =>
        SummarizeUsage(indexes.Select(index => (index, (AntigravityTranscriptIndex?)null)),
            firstDay, lastDay, includeActivity, includeAnalysis, token);

    internal static LocalTokenReading SummarizeUsage(
        IEnumerable<(AntigravityTranscriptIndex Index, AntigravityTranscriptIndex? Checkpoint)> indexes,
        DateOnly firstDay, DateOnly lastDay, bool includeActivity, bool includeAnalysis, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!includeActivity && !includeAnalysis) return new(QuotaSource.Antigravity, [], null);
        // The reader rebuilds all indexes and checkpoints on a zone change.
        // Within this scan the UTC timestamp already determines the local day.
        var seen = new HashSet<(StepKey Key, long Total, ulong Fingerprint)>();
        var activity = includeActivity ? new SortedDictionary<DateOnly, long>() : null;
        var analysis = includeAnalysis ? new SortedDictionary<DateOnly, UsageTotals>() : null;
        DateOnly? missingThrough = null;
        var undatedGap = false;
        var visited = 0;
        // A chart-only copy can survive while the host rebuilds a detailed index.
        // Prefer the detailed copy and count any still-unmatched totals just once.
        if (includeAnalysis)
        {
            indexes = indexes.OrderBy(item => item.Index._analysis is null).ToArray();
            // A malformed write count and an omitted one can give the same
            // subtotal. Count that step once, unpriced, whatever the file order.
            foreach (var (index, checkpoint) in indexes)
            {
                token.ThrowIfCancellationRequested();
                if (index._analysis?.InvalidWrites is not { } keys) continue;
                foreach (var key in keys) Add(index, checkpoint, key, index._steps[key]);
            }
        }
        foreach (var (index, checkpoint) in indexes)
        {
            token.ThrowIfCancellationRequested();
            undatedGap |= index._gaps?.Undated == true || index.HasPartialLine;
            if (includeAnalysis && !undatedGap && index._gaps?.LatestInRange(firstDay, lastDay) is { } gap)
                MarkGap(gap);
            foreach (var (key, step) in index._steps) Add(index, checkpoint, key, step);
        }
        token.ThrowIfCancellationRequested();
        return new(QuotaSource.Antigravity,
            activity?.Select(pair => new DailyTokenUsage(pair.Key, pair.Value) { Source = TokenUsageSource.Local })
                .ToArray() ?? [],
            analysis is null ? null : new(QuotaSource.Antigravity, UsageAnalysisScope.Local, lastDay,
                analysis.Select(pair => new DailyUsageAnalysis(pair.Key, pair.Value)).ToArray(),
                undatedGap || missingThrough.HasValue, undatedGap ? null : missingThrough));

        void Add(AntigravityTranscriptIndex index, AntigravityTranscriptIndex? checkpoint, StepKey key, Step step)
        {
            if (++visited % 256 == 0) token.ThrowIfCancellationRequested();
            if (step.Day < firstDay || step.Day > lastDay || step.Total == 0) return;
            // A rebuilt prefix can precede a conflict already seen later in this
            // file. Check it before deduplication so a valid fork still counts.
            if (checkpoint is not null && checkpoint._steps.GetValueOrDefault(key) != step) return;
            if (!seen.Add((key, step.Total, step.Fingerprint))) return;
            if (activity is not null)
            {
                var tokens = activity.GetValueOrDefault(step.Day);
                activity[step.Day] = Math.Min(tokens, long.MaxValue - step.Total) + step.Total;
            }
            if (analysis is null) return;
            if (index._analysis is null || !index._analysis.Samples.TryGetValue(key, out var sample))
            {
                MarkGap(step.Day);
                return;
            }
            var sum = analysis.GetValueOrDefault(step.Day).Add(sample);
            if (sum.Total is null) MarkGap(step.Day);
            analysis[step.Day] = sum;
        }

        void MarkGap(DateOnly day)
        {
            if (!missingThrough.HasValue || day > missingThrough) missingThrough = day;
        }
    }

    // The desktop JSONL format is not a versioned API. Only recognize the top-level
    // counters of a successful planner response. Unknown values are never decoded.
    private void Observe(ReadOnlySpan<byte> line, DateOnly firstDay, TimeZoneInfo zone, bool oversized = false)
    {
        if (line.Trim(" \r\t"u8).IsEmpty) return;
        var seen = Column.None;
        var invalid = oversized;
        var invalidOptional = Column.None;
        DateTimeOffset? created = null;
        Span<char> modelBuffer = stackalloc char[MaximumModelBytes];
        var modelLength = 0;
        long? number = null, uncached = null, cached = null, output = null;
        long? written = null, creation = null, thinking = null;
        try
        {
            var reader = new Utf8JsonReader(line, isFinalBlock: !oversized, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var key = Name(ref reader);
                invalid |= (seen & key) != 0;
                seen |= key;
                if (!reader.Read()) break;
                switch (key)
                {
                    case Column.Source:
                        if (reader.TokenType != JsonTokenType.String) invalid = true;
                        else if (!reader.ValueTextEquals("MODEL"u8)) return;
                        break;
                    case Column.Type:
                        if (reader.TokenType != JsonTokenType.String) invalid = true;
                        else if (!reader.ValueTextEquals("PLANNER_RESPONSE"u8)) return;
                        break;
                    case Column.Status:
                        if (reader.TokenType != JsonTokenType.String) invalid = true;
                        else if (!reader.ValueTextEquals("DONE"u8)) return;
                        break;
                    case Column.Created:
                        if (reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length >= 20 &&
                            (reader.ValueSpan.EndsWith("Z"u8) || reader.ValueSpan.EndsWith("+00:00"u8)) &&
                            reader.TryGetDateTimeOffset(out var stamp) && stamp > DateTimeOffset.UnixEpoch)
                        {
                            created = stamp;
                        }
                        break;
                    case Column.Model: modelLength = ReadModel(ref reader, modelBuffer); break;
                    case Column.Number: number = Count(ref reader); break;
                    case Column.Input: uncached = Count(ref reader); break;
                    case Column.Cached: cached = Count(ref reader); break;
                    case Column.Output: output = Count(ref reader); break;
                    case Column.Written or Column.Creation or Column.Thinking:
                        var amount = Count(ref reader);
                        if (amount is null && reader.TokenType != JsonTokenType.Null) invalidOptional |= key;
                        if (key == Column.Written) written = amount;
                        else if (key == Column.Creation) creation = amount;
                        else thinking = amount;
                        break;
                }
                if (!reader.TrySkip()) break;
            }
            if (!oversized && (reader.TokenType != JsonTokenType.EndObject || reader.Read())) throw new JsonException();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            invalid = true;
        }

        const Column required = Column.Source | Column.Type | Column.Status;
        if (!invalid && (seen & (Column.Source | Column.Type)) == 0) return;
        if (created is null)
        {
            MarkMissing(null);
            return;
        }
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(created.Value, zone).DateTime);
        if (day < firstDay) return;
        if (day > LastIndexedDay) LastIndexedDay = day;
        if (invalid || (seen & required) != required || number is null ||
            uncached is null || cached is null || output is null ||
            uncached.Value > long.MaxValue - cached.Value ||
            uncached.Value + cached.Value > long.MaxValue - output.Value)
        {
            MarkMissing(day);
            return;
        }

        // Ordinary input, cache reads and explicit writes are separate columns.
        // A missing write count leaves a visible subtotal and an unknown breakdown.
        var writes = written ?? creation;
        var invalidWrites = (written.HasValue && creation.HasValue && written != creation) ||
            (invalidOptional & (Column.Written | Column.Creation)) != 0;
        if (invalidWrites)
        {
            writes = null;
            MarkMissing(day);
        }
        var subtotal = uncached.Value + cached.Value;
        if (writes > long.MaxValue - subtotal - output.Value)
        {
            MarkMissing(day);
            return;
        }
        var input = subtotal + writes.GetValueOrDefault();
        var total = input + output.Value;
        if (total == 0) return;
        var model = modelBuffer[..modelLength];
        if (model.IsEmpty) MarkMissing(day);
        // Thinking is already included in output.
        if (thinking > output || invalidOptional.HasFlag(Column.Thinking))
        {
            thinking = null;
            MarkMissing(day);
        }
        var fingerprint = Fingerprint(model, input, cached.Value, writes, output.Value, thinking);
        Record(new(number.Value, created.Value.UtcTicks), new(day, total, fingerprint),
            new(total, input, cached, writes, output, thinking), model, invalidWrites);
    }

    private void Record(StepKey key, Step step, UsageBreakdown usage, ReadOnlySpan<char> model, bool invalidWrites)
    {
        if (_steps.TryGetValue(key, out var prior))
        {
            if (prior.Total == 0) return;
            if (prior == step)
            {
                if (invalidWrites) SuppressPrice();
                return;
            }
            // Suppress only this conflicting timestamp, including further retries.
            _steps[key] = new(step.Day, 0, 0);
            _corrections++;
            _analysis?.Samples.Remove(key);
            _analysis?.InvalidWrites?.Remove(key);
            MarkMissing(step.Day);
            return;
        }
        if (_steps.Count >= MaximumSteps)
        {
            MarkMissing(step.Day);
            return;
        }
        _steps.Add(key, step);
        if (_analysis is null) return;

        if (_analysis.TrackDay(key.Number, step.Day) is { } repeated) MarkMissing(repeated);
        if (invalidWrites) SuppressPrice();
        else _analysis.Samples.Add(key,
            TokenSourceProfile.Antigravity.Analyze(usage, model.IsEmpty ? null : model.ToString()));

        void SuppressPrice()
        {
            // Unlike an omitted field, an invalid write count can put the known
            // subtotal in the wrong pricing tier. Keep the verified token counts.
            if (_analysis is null || !(_analysis.InvalidWrites ??= []).Add(key)) return;
            _analysis.Samples[key] = UsageTotals.FromSample(usage, null);
            _corrections++;
        }
    }

    // Hash normalized fields, not the source row. Missing optional counts must
    // differ from explicit zeroes. Never keep model strings in the index.
    private static ulong Fingerprint(ReadOnlySpan<char> model, long input, long cached, long? writes, long output, long? thinking)
    {
        const int header = 5 * sizeof(long);
        Span<byte> bytes = stackalloc byte[header + MaximumModelBytes];
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, input);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[8..], cached);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[16..], writes ?? -1);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[24..], output);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[32..], thinking ?? -1);
        var length = header + Encoding.UTF8.GetBytes(model, bytes[header..]);
        SHA256.HashData(bytes[..length], hash);
        bytes.Clear();
        return BinaryPrimitives.ReadUInt64LittleEndian(hash);
    }

    private static int ReadModel(ref Utf8JsonReader reader, scoped Span<char> target)
    {
        if (reader.TokenType != JsonTokenType.String || reader.ValueSpan.Length > MaximumModelBytes) return 0;
        try
        {
            var model = target[..reader.CopyString(target)];
            if (model.Trim().IsEmpty) return 0;
            foreach (var character in model)
                if (char.IsControl(character)) return 0;
            return model.Length;
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    }

    private void MarkMissing(DateOnly? day) => (_gaps ??= new()).Add(day);

    private static long? Count(ref Utf8JsonReader reader) =>
        reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var count) && count >= 0 ? count : null;

    [Flags]
    private enum Column
    {
        None = 0, Source = 1, Type = 2, Status = 4, Created = 8, Number = 16, Model = 32,
        Input = 64, Cached = 128, Output = 256, Thinking = 512, Written = 1024, Creation = 2048
    }

    private static Column Name(ref Utf8JsonReader reader)
    {
        if (reader.ValueTextEquals("source"u8)) return Column.Source;
        if (reader.ValueTextEquals("type"u8)) return Column.Type;
        if (reader.ValueTextEquals("status"u8)) return Column.Status;
        if (reader.ValueTextEquals("created_at"u8)) return Column.Created;
        if (reader.ValueTextEquals("step_index"u8)) return Column.Number;
        if (reader.ValueTextEquals("model"u8)) return Column.Model;
        if (reader.ValueTextEquals("input_tokens"u8)) return Column.Input;
        if (reader.ValueTextEquals("cache_read_tokens"u8)) return Column.Cached;
        if (reader.ValueTextEquals("output_tokens"u8)) return Column.Output;
        if (reader.ValueTextEquals("thinking_tokens"u8)) return Column.Thinking;
        if (reader.ValueTextEquals("cache_write_tokens"u8)) return Column.Written;
        if (reader.ValueTextEquals("cache_creation_input_tokens"u8)) return Column.Creation;
        return Column.None;
    }
}
