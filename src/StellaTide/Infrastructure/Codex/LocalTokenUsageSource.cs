using System.Buffers;
using System.IO;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text.Json;
using StellaTide.Domain;
using StellaTide.Infrastructure.Windows;

namespace StellaTide.Infrastructure.Codex;

internal sealed class LocalTokenUsageSource(string codexHome, TimeZoneInfo? timeZone = null, string? cachePath = null)
{
    private const int ReadBufferSize = 64 * 1024;
    private const int ScanByteLimit = 128 * 1024 * 1024;
    private const int RolloutByteLimit = 16 * 1024 * 1024;
    private const int MaximumEventBytes = 16 * 1024;
    private const long SaveIntervalMs = 120_000;
    private readonly TimeZoneInfo? _timeZone = timeZone;
    private readonly LocalTokenUsageCache? _cache = cachePath is null ? null : new(cachePath);
    private string _cacheScope = string.Empty;
    private long _nextSave;
    private bool _cacheDirty;
    private bool _scanning;
    private byte[]? _readBuffer;
    private readonly Dictionary<string, Rollout> _rollouts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RolloutFile> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly EnumerationOptions _fileOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };
    private DateOnly _firstScannedDay = DateOnly.MaxValue;
    private TimeZoneInfo? _scannedTimeZone;

    public IReadOnlyList<DailyTokenUsage> ReadRecent(
        DateOnly firstDay,
        DateOnly lastDay,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (firstDay > lastDay)
        {
            return [];
        }

        var localZone = _timeZone ?? TimeZoneInfo.Local;
        var reset = firstDay < _firstScannedDay || !Equals(_scannedTimeZone, localZone);
        var prune = !reset && firstDay > _firstScannedDay;
        FindRecentRollouts(firstDay, cancellationToken);
        if (reset)
        {
            _rollouts.Clear();
            if (_cache is not null)
            {
                _cacheScope = LocalTokenUsageCache.ScopeFor(codexHome, localZone);
                Restore(firstDay, lastDay, cancellationToken);
                _nextSave = 0;
            }
        }
        _firstScannedDay = firstDay;
        _scannedTimeZone = localZone;

        foreach (var missingName in _rollouts.Keys.Where(name => !_files.ContainsKey(name)).ToArray())
        {
            _rollouts.Remove(missingName);
            prune = true;
        }

        var scanning = ReadPending(firstDay, localZone, cancellationToken);
        if (prune)
        {
            foreach (var rollout in _rollouts.Values)
            {
                foreach (var expired in rollout.DailyTokens.Keys.Where(d => d < firstDay).ToArray())
                {
                    rollout.DailyTokens.Remove(expired);
                }
            }
        }

        // Batch appends rather than rewriting the entire index on each five-second tick.
        if (_cache is not null && lastDay.DayNumber - firstDay.DayNumber < TokenActivitySummary.HistoryDays &&
            (prune || _cacheDirty && (Environment.TickCount64 >= _nextSave || _scanning && !scanning)))
        {
            _cacheDirty = !TrySave(firstDay, lastDay, cancellationToken);
            _nextSave = Environment.TickCount64 + SaveIntervalMs;
        }
        _scanning = scanning;

        var totals = new SortedDictionary<DateOnly, long>();
        foreach (var rollout in _rollouts.Values)
        {
            foreach (var (day, tokens) in rollout.DailyTokens)
            {
                if (day >= firstDay && day <= lastDay)
                {
                    totals[day] = AddTokens(totals.GetValueOrDefault(day), tokens);
                }
            }
        }
        return totals.Select(total => new DailyTokenUsage(total.Key, total.Value)).ToArray();
    }

    private bool ReadPending(DateOnly firstDay, TimeZoneInfo localZone, CancellationToken cancellationToken)
    {
        var scanning = false;
        var remaining = ScanByteLimit;
        var pending = _files.Values.Where(file =>
            !_rollouts.TryGetValue(file.Name, out var indexed) || !indexed.IsUpToDate(file));
        byte[]? buffer = null;
        try
        {
            foreach (var file in pending.OrderByDescending(file => file.LastWriteTimeUtc))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (remaining == 0)
                {
                    return true;
                }
                if (!_rollouts.TryGetValue(file.Name, out var rollout))
                {
                    rollout = new Rollout();
                    _rollouts.Add(file.Name, rollout);
                }
                buffer = _readBuffer ??= new byte[ReadBufferSize];
                remaining -= ReadRollout(file, rollout, firstDay, localZone, buffer,
                    Math.Min(remaining, RolloutByteLimit), cancellationToken);
                scanning |= rollout.Position < file.Length;
                _cacheDirty = true;
            }
            return scanning;
        }
        finally
        {
            if (buffer is not null)
            {
                Array.Clear(buffer);
            }
        }
    }

    private void Restore(DateOnly firstDay, DateOnly lastDay, CancellationToken cancellationToken)
    {
        var snapshot = _cache!.Load(_cacheScope, firstDay, lastDay);
        if (snapshot is not null)
        {
            foreach (var file in _files.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (snapshot.Files.TryGetValue(LocalTokenUsageCache.KeyFor(file.Name), out var entry) &&
                    Rollout.Restore(file, entry, firstDay, snapshot.LastDay) is { } rollout)
                {
                    _rollouts.Add(file.Name, rollout);
                }
            }
        }
        _cacheDirty = snapshot is null || snapshot.FirstDay != firstDay || snapshot.Files.Count != _rollouts.Count;
    }

    private bool TrySave(DateOnly firstDay, DateOnly lastDay, CancellationToken cancellationToken)
    {
        var entries = new Dictionary<string, LocalTokenUsageCache.Entry>(StringComparer.Ordinal);
        foreach (var file in _files.Values.OrderByDescending(f => f.LastWriteTimeUtc))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_rollouts.TryGetValue(file.Name, out var rollout) && rollout.Checkpoint(file, lastDay) is { } entry)
            {
                entries.Add(LocalTokenUsageCache.KeyFor(file.Name), entry);
                if (entries.Count == LocalTokenUsageCache.MaximumEntries)
                {
                    break;
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return _cache!.TrySave(_cacheScope, firstDay, lastDay, entries);
    }

    private readonly record struct RolloutFile(
        string Directory, string Name, DateTime CreationTimeUtc, DateTime LastWriteTimeUtc, long Length)
    {
        public string FullName => Path.Combine(Directory, Name);
    }

    private void FindRecentRollouts(DateOnly firstDay, CancellationToken cancellationToken)
    {
        // A one-day margin covers the UTC offset without treating a rollout's file date as a usage date.
        var cutoff = firstDay == DateOnly.MinValue
            ? DateTime.MinValue
            : firstDay.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        _files.Clear();
        // Reuse indexed names and one directory string per folder. Only files we open need a full path.
        var names = _rollouts.GetAlternateLookup<ReadOnlySpan<char>>();
        var parent = string.Empty;
        RolloutFile Describe(ref FileSystemEntry entry)
        {
            if (!entry.Directory.SequenceEqual(parent))
            {
                parent = entry.Directory.ToString();
            }
            if (!names.TryGetValue(entry.FileName, out var name, out _) || !entry.FileName.SequenceEqual(name))
            {
                name = entry.FileName.ToString();
            }
            return new(parent, name, entry.CreationTimeUtc.UtcDateTime, entry.LastWriteTimeUtc.UtcDateTime, entry.Length);
        }

        foreach (var folder in new[] { "sessions", "archived_sessions" })
        {
            var directory = new DirectoryInfo(Path.Combine(codexHome, folder));
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            try
            {
                var recent = new FileSystemEnumerable<RolloutFile>(directory.FullName, Describe, _fileOptions)
                {
                    ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return !entry.IsDirectory && entry.LastWriteTimeUtc.UtcDateTime >= cutoff &&
                            entry.FileName.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) &&
                            entry.FileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
                    }
                };
                foreach (var file in recent)
                {
                    if (!_files.TryGetValue(file.Name, out var existing) ||
                        file.LastWriteTimeUtc > existing.LastWriteTimeUtc ||
                        file.LastWriteTimeUtc == existing.LastWriteTimeUtc && file.Length > existing.Length)
                    {
                        _files[file.Name] = file;
                    }
                }
            }
            catch (IOException)
            {
                // A rollout directory can move while Codex is archiving it.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static int ReadRollout(
        RolloutFile file,
        Rollout rollout,
        DateOnly firstDay,
        TimeZoneInfo localZone,
        byte[] buffer,
        int budget,
        CancellationToken cancellationToken)
    {
        var consumed = 0;
        try
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.SequentialScan);
            if (!rollout.CanResume(file, stream))
            {
                rollout.Reset();
            }
            rollout.LastWriteTimeUtc = file.LastWriteTimeUtc;
            rollout.CreationTimeUtc = file.CreationTimeUtc;
            rollout.Directory = file.Directory;
            stream.Position = rollout.Position;
            while (consumed < budget)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = stream.Read(buffer, 0, Math.Min(buffer.Length, budget - consumed));
                if (read == 0)
                {
                    break;
                }
                rollout.IndexChunk(buffer.AsMemory(0, read), firstDay, localZone);
                consumed += read;
            }
            rollout.CaptureBoundary(stream);
        }
        catch (IOException)
        {
            // Preserve any complete events already indexed and retry on the next background scan.
        }
        catch (UnauthorizedAccessException)
        {
        }
        return consumed;
    }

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

    private sealed class Rollout
    {
        private ArrayBufferWriter<byte>? _pending;
        private byte[]? _fingerprint;
        private long _changed;
        private bool _skipLine;
        private long _previousTotal;
        private byte[]? _restoredBaseline;

        public Dictionary<DateOnly, long> DailyTokens { get; } = new();
        public long Position { get; private set; }
        public DateTime LastWriteTimeUtc { get; set; }
        public DateTime CreationTimeUtc { get; set; }
        public string? Directory { get; set; }

        public bool IsUpToDate(RolloutFile file) =>
            Position == file.Length &&
            LastWriteTimeUtc == file.LastWriteTimeUtc &&
            CreationTimeUtc == file.CreationTimeUtc &&
            Directory == file.Directory;

        public static Rollout? Restore(RolloutFile file, LocalTokenUsageCache.Entry entry, DateOnly firstDay, DateOnly lastDay)
        {
            if (entry is not { Length: > 0, Sample.Length: SHA256.HashSizeInBytes,
                    Baseline.Length: SHA256.HashSizeInBytes, Days.Count: <= TokenActivitySummary.HistoryDays } ||
                entry.Length > file.Length || entry.Created != file.CreationTimeUtc.Ticks ||
                entry.Written <= 0 || entry.Written > DateTime.MaxValue.Ticks ||
                entry.Days.Any(day => day.Key > lastDay || day.Value < 0))
            {
                return null;
            }

            var restored = new Rollout
            {
                Position = entry.Length,
                Directory = file.Directory,
                CreationTimeUtc = file.CreationTimeUtc,
                LastWriteTimeUtc = new DateTime(entry.Written, DateTimeKind.Utc),
                _changed = entry.Changed,
                _fingerprint = entry.Sample,
                _restoredBaseline = entry.Baseline
            };
            try
            {
                using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.RandomAccess);
                if (!restored.CanResume(file, stream))
                {
                    return null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            foreach (var (day, tokens) in entry.Days)
            {
                if (day >= firstDay)
                {
                    restored.DailyTokens.Add(day, tokens);
                }
            }
            return restored;
        }

        public LocalTokenUsageCache.Entry? Checkpoint(RolloutFile file, DateOnly lastDay)
        {
            if (_fingerprint is null || !IsUpToDate(file) || Position == 0 || _skipLine || _pending is { WrittenCount: > 0 } ||
                DailyTokens.Keys.Any(day => day > lastDay))
            {
                return null;
            }
            return new(Position, CreationTimeUtc.Ticks, LastWriteTimeUtc.Ticks, _changed, _fingerprint,
                _restoredBaseline ?? Baseline(_previousTotal), DailyTokens);
        }

        public bool CanResume(RolloutFile file, FileStream stream)
        {
            if (Position == 0)
            {
                return true;
            }
            var length = stream.Length;
            var changed = FileChangeStamp.Read(stream.SafeFileHandle);
            if (_fingerprint is null || length < Position || CreationTimeUtc != file.CreationTimeUtc ||
                file.LastWriteTimeUtc < LastWriteTimeUtc || changed < _changed ||
                length == Position && (LastWriteTimeUtc != file.LastWriteTimeUtc || _changed != changed))
            {
                return false;
            }

            return Sample(stream).AsSpan().SequenceEqual(_fingerprint);
        }

        public void CaptureBoundary(FileStream stream)
        {
            // Keep a buffer across scans only when a record straddles the read boundary.
            if (_pending is { WrittenCount: 0 })
            {
                _pending = null;
            }
            _fingerprint = Sample(stream);
            _changed = FileChangeStamp.Read(stream.SafeFileHandle);
        }

        // Check the already indexed prefix, including the old EOF if the log has grown.
        private byte[] Sample(Stream stream)
        {
            const int size = 256;
            Span<byte> bytes = stackalloc byte[3 * size];
            stream.Position = 0;
            if (Position <= bytes.Length)
            {
                stream.ReadExactly(bytes[..(int)Position]);
                return SHA256.HashData(bytes[..(int)Position]);
            }
            stream.ReadExactly(bytes[..size]);
            stream.Position = (Position - size) / 2;
            stream.ReadExactly(bytes[size..(2 * size)]);
            stream.Position = Position - size;
            stream.ReadExactly(bytes[(2 * size)..]);
            return SHA256.HashData(bytes);
        }

        public void Reset()
        {
            Position = 0;
            _pending?.Clear();
            _skipLine = false;
            _previousTotal = 0;
            _restoredBaseline = null;
            _fingerprint = null;
            DailyTokens.Clear();
        }

        public void IndexChunk(ReadOnlyMemory<byte> chunk, DateOnly firstDay, TimeZoneInfo localZone)
        {
            Position += chunk.Length;
            _fingerprint = null;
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
                : total >= last && Baseline(total - last).AsSpan().SequenceEqual(_restoredBaseline);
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

        private static byte[] Baseline(long total) => SHA256.HashData(BitConverter.GetBytes(total));
    }
}
