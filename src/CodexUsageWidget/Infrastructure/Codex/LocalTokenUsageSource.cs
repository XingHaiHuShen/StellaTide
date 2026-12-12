using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using CodexUsageWidget.Domain;

namespace CodexUsageWidget.Infrastructure.Codex;

internal sealed class LocalTokenUsageSource(string codexHome, TimeZoneInfo? timeZone = null)
{
    private const int ReadBufferSize = 64 * 1024;
    private const int ScanByteLimit = 128 * 1024 * 1024;
    private const int RolloutByteLimit = 16 * 1024 * 1024;
    private const int MaximumEventBytes = 16 * 1024;
    private const int FingerprintBytes = 32;
    private readonly TimeZoneInfo? _timeZone = timeZone;
    private readonly Dictionary<string, Rollout> _rollouts = new(StringComparer.OrdinalIgnoreCase);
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
        if (firstDay < _firstScannedDay || !Equals(_scannedTimeZone, localZone))
        {
            _rollouts.Clear();
        }
        _firstScannedDay = firstDay;
        _scannedTimeZone = localZone;

        var files = FindRecentRollouts(firstDay, cancellationToken);
        foreach (var missingName in _rollouts.Keys.Where(name => !files.ContainsKey(name)).ToArray())
        {
            _rollouts.Remove(missingName);
        }

        var buffer = new byte[ReadBufferSize];
        var remaining = ScanByteLimit;
        foreach (var file in files.Values.OrderByDescending(file => file.LastWriteTimeUtc))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (remaining == 0)
            {
                break;
            }
            if (!_rollouts.TryGetValue(file.Name, out var rollout))
            {
                rollout = new Rollout();
                _rollouts.Add(file.Name, rollout);
            }
            if (!rollout.IsUpToDate(file))
            {
                remaining -= ReadRollout(file, rollout, firstDay, localZone, buffer,
                    Math.Min(remaining, RolloutByteLimit), cancellationToken);
            }
        }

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

    private Dictionary<string, FileInfo> FindRecentRollouts(DateOnly firstDay, CancellationToken cancellationToken)
    {
        // A one-day margin covers the UTC offset without treating a rollout's file date as a usage date.
        var cutoff = firstDay == DateOnly.MinValue
            ? DateTime.MinValue
            : firstDay.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var files = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in new[] { "sessions", "archived_sessions" })
        {
            var directory = new DirectoryInfo(Path.Combine(codexHome, folder));
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            try
            {
                foreach (var file in directory.EnumerateFiles("rollout-*.jsonl", _fileOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (file.LastWriteTimeUtc >= cutoff &&
                        (!files.TryGetValue(file.Name, out var existing) ||
                         file.LastWriteTimeUtc > existing.LastWriteTimeUtc ||
                         file.LastWriteTimeUtc == existing.LastWriteTimeUtc && file.Length > existing.Length))
                    {
                        files[file.Name] = file;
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
        return files;
    }

    private static int ReadRollout(
        FileInfo file,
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
        private readonly ArrayBufferWriter<byte> _pending = new();
        private readonly byte[] _fingerprint = new byte[FingerprintBytes];
        private int _fingerprintLength;
        private bool _skipLine;
        private long? _previousTotal;

        public Dictionary<DateOnly, long> DailyTokens { get; } = new();
        public long Position { get; private set; }
        public DateTime LastWriteTimeUtc { get; set; }
        public DateTime CreationTimeUtc { get; set; }

        public bool IsUpToDate(FileInfo file) =>
            Position == file.Length &&
            LastWriteTimeUtc == file.LastWriteTimeUtc &&
            CreationTimeUtc == file.CreationTimeUtc;

        public bool CanResume(FileInfo file, Stream stream)
        {
            if (Position == 0)
            {
                return true;
            }
            if (stream.Length < Position || CreationTimeUtc != file.CreationTimeUtc ||
                stream.Length == Position && LastWriteTimeUtc != file.LastWriteTimeUtc)
            {
                return false;
            }

            Span<byte> previous = stackalloc byte[FingerprintBytes];
            stream.Position = Position - _fingerprintLength;
            stream.ReadExactly(previous[.._fingerprintLength]);
            Span<byte> hash = stackalloc byte[FingerprintBytes];
            SHA256.HashData(previous[.._fingerprintLength], hash);
            return hash.SequenceEqual(_fingerprint);
        }

        public void Reset()
        {
            Position = 0;
            _pending.Clear();
            _skipLine = false;
            _previousTotal = null;
            DailyTokens.Clear();
        }

        public void IndexChunk(ReadOnlyMemory<byte> chunk, DateOnly firstDay, TimeZoneInfo localZone)
        {
            Position += chunk.Length;
            _fingerprintLength = Math.Min(chunk.Length, FingerprintBytes);
            SHA256.HashData(chunk.Span[^_fingerprintLength..], _fingerprint);
            while (!chunk.IsEmpty)
            {
                var newline = chunk.Span.IndexOf((byte)'\n');
                if (newline < 0)
                {
                    SavePending(chunk.Span);
                    return;
                }

                var line = chunk[..newline];
                if (!_skipLine && _pending.WrittenCount == 0)
                {
                    IndexLine(line, firstDay, localZone);
                }
                else
                {
                    SavePending(line.Span);
                    if (!_skipLine)
                    {
                        IndexLine(_pending.WrittenMemory, firstDay, localZone);
                    }
                }

                _pending.Clear();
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
            if (_pending.WrittenCount + fragment.Length > MaximumEventBytes)
            {
                _pending.Clear();
                _skipLine = true;
                return;
            }
            _pending.Write(fragment);
        }

        private void IndexLine(ReadOnlyMemory<byte> line, DateOnly firstDay, TimeZoneInfo localZone)
        {
            if (line.Length > MaximumEventBytes ||
                !TryReadUsage(line, out var timestamp, out var total, out var last, out var isContextEstimate))
            {
                return;
            }

            // Duplicate snapshots keep the same total. A first or reset snapshot can include inherited history.
            var prior = _previousTotal.GetValueOrDefault();
            _previousTotal = total;
            if (isContextEstimate || last == 0 || total - prior != last)
            {
                return;
            }

            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timestamp, localZone).DateTime);
            if (day >= firstDay)
            {
                DailyTokens[day] = AddTokens(DailyTokens.GetValueOrDefault(day), last);
            }
        }
    }
}
