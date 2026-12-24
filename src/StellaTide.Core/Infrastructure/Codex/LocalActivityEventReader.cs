using System.IO;
using System.IO.Enumeration;
using System.Text.Json;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Codex;

internal sealed class LocalActivityEventReader(string codexHome, Func<string, FileStream>? openRead = null)
{
    private const int WindowBytes = 1024 * 1024;
    private const int ScanBytes = 8 * WindowBytes;
    private static readonly TimeSpan RecoveryWindow = TimeSpan.FromMinutes(10);
    private readonly DirectoryInfo _sessions = new(Path.Combine(codexHome, "sessions"));
    private readonly Dictionary<string, Rollout> _rollouts = new(StringComparer.OrdinalIgnoreCase);
    private long _scan;
    // The recovery loop reads serially but can resume on a different worker each time.
    // Keep a single window per reader instead of leaving a large pooled array on each worker.
    private byte[]? _window;
    private readonly EnumerationOptions _options = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public IReadOnlyList<CodexActivitySignal> ReadChanges(DateTime startedAtUtc, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var changes = new List<CodexActivitySignal>();
        byte[]? buffer = null;
        try
        {
            _sessions.Refresh();
            if (!_sessions.Exists || _sessions.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return changes;
            }

            var budget = ScanBytes;
            foreach (var file in ChangedFiles(startedAtUtc - RecoveryWindow, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (budget < 2 * WindowBytes)
                {
                    break;
                }

                try
                {
                    buffer = _window ??= new byte[WindowBytes];
                    using var stream = openRead is null
                        ? new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.SequentialScan)
                        : openRead(file.FullName);
                    var rollout = _rollouts[file.Name];
                    var cursor = rollout.Cursor ??= new Cursor();
                    cursor.Read(file, stream, buffer, ref budget, startedAtUtc, changes, rollout.Baseline,
                        cancellationToken);
                    rollout.Baseline = null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Skip a locked or moving file without delaying other sessions.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Codex can move a rollout while we enumerate the active sessions.
        }
        finally
        {
            if (buffer is not null)
            {
                Array.Clear(buffer);
            }
        }

        return changes;
    }

    private sealed class Rollout
    {
        public long Seen;
        public (long Length, DateTime Created)? Baseline;
        public Cursor? Cursor;
    }

    // Windows can defer last-write updates while Codex holds the rollout open.
    // Remember only metadata for untouched history, with no path or FileInfo
    // allocation on subsequent polls. Advance a baseline only after reading it.
    private List<FileInfo> ChangedFiles(DateTime cutoff, CancellationToken cancellationToken)
    {
        var names = _rollouts.GetAlternateLookup<ReadOnlySpan<char>>();
        var scan = ++_scan;
        int seen = 0;
        var changed = new FileSystemEnumerable<FileInfo>(_sessions.FullName,
            static (ref FileSystemEntry entry) => (FileInfo)entry.ToFileSystemInfo(), _options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.IsDirectory || !entry.FileName.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) ||
                    !entry.FileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) return false;

                if (!names.TryGetValue(entry.FileName, out var rollout))
                    names[entry.FileName] = rollout = new Rollout();
                if (rollout.Seen != scan) seen++;
                rollout.Seen = scan;
                if (rollout.Cursor is { } cursor) return !cursor.CaughtUp(ref entry);
                if (entry.LastWriteTimeUtc.UtcDateTime >= cutoff) return true;

                var created = entry.CreationTimeUtc.UtcDateTime;
                if (rollout.Baseline is { } prior && prior.Created == created && entry.Length > prior.Length)
                    return true;
                rollout.Baseline = (entry.Length, created);
                return false;
            }
        }.ToList();
        if (seen < _rollouts.Count)
        {
            foreach (var (name, rollout) in _rollouts)
                if (rollout.Seen != scan) _rollouts.Remove(name);
        }
        changed.Sort(static (left, right) => right.LastWriteTimeUtc.CompareTo(left.LastWriteTimeUtc));
        return changed;
    }

    private sealed class Cursor
    {
        private readonly Queue<string> _previousTurns = new();
        private string? _session;
        private CodexActivitySignal? _last;
        private LocalQuestionState? _questions;
        private (string Turn, long Timestamp)? _batch;
        private long _position;
        private long _length;
        private DateTime _created;
        private DateTime _modified;
        private bool _headerPending = true;

        public bool CaughtUp(ref FileSystemEntry file) =>
            _length == file.Length && _created == file.CreationTimeUtc.UtcDateTime && _modified == file.LastWriteTimeUtc.UtcDateTime;

        public void Read(FileInfo file, FileStream stream, Memory<byte> buffer, ref int budget, DateTime startedAtUtc,
            List<CodexActivitySignal> changes, (long Length, DateTime Created)? baseline, CancellationToken cancellationToken)
        {
            var length = stream.Length;
            var caughtUp = true;
            if (_created != file.CreationTimeUtc || length <= _length || _headerPending)
            {
                var header = ReadHeader(stream, buffer, ref budget);
                var session = header.IsEmpty ? null : ReadSessionId(file.Name, header);
                // A filesystem without a stable birth time can report the last
                // write as creation on every append. Recheck the header without
                // replaying the turn or losing an unanswered question.
                bool mirrored = _created == _modified && file.CreationTimeUtc == file.LastWriteTimeUtc;
                bool reset = _session != session || length < _length || !mirrored && _created != file.CreationTimeUtc;
                if (reset)
                {
                    _previousTurns.Clear();
                    _last = null;
                    _questions = null;
                }
                if (reset || length <= _length || _headerPending)
                {
                    _batch = null;
                    // Resume a known old file at the observed boundary. A new or
                    // replaced file still starts at its bounded tail.
                    _position = baseline is { } prior && prior.Created == file.CreationTimeUtc && prior.Length < length
                        ? prior.Length : Math.Max(0, length - buffer.Length);
                }
                _headerPending = header.IsEmpty && length < buffer.Length;
                _session = session;
            }

            if (_session is not null)
            {
                var count = (int)Math.Min(length - _position, buffer.Length);
                caughtUp = count == length - _position;
                stream.Position = Math.Max(0, _position - 1);
                var skipFragment = _position > 0 && stream.ReadByte() != '\n';
                budget -= count;
                stream.ReadExactly(buffer.Span[..count]);
                var data = buffer[..count];
                var previous = _last;
                var first = changes.Count;
                while (data.Span.IndexOf((byte)'\n') is >= 0 and var newline)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var line = data[..newline];
                    data = data[(newline + 1)..];
                    if (skipFragment)
                    {
                        skipFragment = false;
                        continue;
                    }
                    if (ReadEvent(line, _session, startedAtUtc, _last, _questions, ref _batch,
                            out var progress, out var markers) is { } signal)
                    {
                        if (signal.Kind == CodexActivitySignalKind.ToolBatchCompleted)
                        {
                            if (!signal.Recovered && _last?.Kind != CodexActivitySignalKind.TurnStopped &&
                                (_last is null || _last.TurnId == signal.TurnId))
                            {
                                changes.Add(signal);
                            }
                        }
                        else
                        {
                            Accept(signal, progress, markers, changes, first);
                        }
                    }
                }

                // Return only the tail state. A historical end can retire a
                // superseded reminder, but is never a new completion alert.
                if (_last != previous && _last is { Recovered: true } &&
                    _last.TimestampTicks >= (startedAtUtc - RecoveryWindow).Ticks)
                {
                    changes.Add(_last);
                }

                // A partial final line is re-read after the next append. Keep no log bytes between reads.
                _position += data.Length == buffer.Length ? count : count - data.Length;
            }
            _created = file.CreationTimeUtc;
            _modified = file.LastWriteTimeUtc;
            _length = caughtUp ? length : _position;
        }

        private void Accept(CodexActivitySignal signal, bool progress, IReadOnlyList<LocalQuestionMarker> markers,
            List<CodexActivitySignal> changes, int first)
        {
            if (_last is { } previous)
            {
                if (signal.TimestampTicks < previous.TimestampTicks || markers.Count == 0 && signal == previous)
                {
                    return;
                }
                if (signal.TurnId == previous.TurnId)
                {
                    var duplicateStart = !progress && signal.Kind == CodexActivitySignalKind.TurnStarted &&
                        previous.Recovered == signal.Recovered;
                    if (duplicateStart || previous.Kind == CodexActivitySignalKind.TurnStopped)
                    {
                        return;
                    }
                }
                else if (signal.Kind == CodexActivitySignalKind.TurnStopped &&
                    previous.Kind == CodexActivitySignalKind.TurnStarted)
                {
                    // A delayed stop for the old turn must not hide the newest active one.
                    return;
                }
            }
            if (markers.Count > 0 && markers[0].Kind is LocalQuestionKind.AsyncAnswered or LocalQuestionKind.SyncAnswered
                && (_last?.TurnId != signal.TurnId || _questions is null))
            {
                return;
            }
            if (_last?.TurnId is { } prior && prior != signal.TurnId)
            {
                // Like the monitor, remember recently superseded turns. Late
                // progress must not discard the current turn's question IDs.
                if (_previousTurns.Contains(signal.TurnId!))
                {
                    return;
                }
                _previousTurns.Enqueue(prior);
                if (_previousTurns.Count > 8)
                {
                    _previousTurns.Dequeue();
                }
            }
            if (_last?.TurnId != signal.TurnId || signal.Kind == CodexActivitySignalKind.TurnStopped)
            {
                _questions = null;
            }
            if (markers.Count > 0 && !(_questions ??= new()).Apply(markers))
            {
                return;
            }
            if (_questions is not null)
            {
                signal = signal with { QuestionsPending = _questions.Pending };
            }
            if (_batch?.Turn != signal.TurnId || signal.Kind == CodexActivitySignalKind.TurnStopped)
            {
                _batch = null;
            }
            var toolCompleted = signal.Kind == CodexActivitySignalKind.ToolCompleted;
            _last = toolCompleted ? signal with { Kind = CodexActivitySignalKind.TurnStarted } : signal;
            var alreadyReported = progress && !toolCompleted && changes.Count > first &&
                changes[^1].TurnId == signal.TurnId && changes[^1].QuestionsPending == signal.QuestionsPending;
            if (!signal.Recovered && !alreadyReported)
            {
                changes.Add(signal);
            }
        }
    }

    private static ReadOnlyMemory<byte> ReadHeader(Stream stream, Memory<byte> buffer, ref int budget)
    {
        var count = 0;
        while (count < buffer.Length)
        {
            var read = stream.Read(buffer.Span.Slice(count, Math.Min(4096, buffer.Length - count)));
            if (read == 0)
            {
                break;
            }
            budget -= read;
            var end = buffer.Span.Slice(count, read).IndexOf((byte)'\n');
            if (end >= 0)
            {
                return buffer[..(count + end)];
            }
            count += read;
        }
        return default;
    }

    private static string? ReadSessionId(string name, ReadOnlyMemory<byte> header)
    {
        try
        {
            using var document = JsonDocument.Parse(header);
            var root = document.RootElement;
            if (!IsType(root, "session_meta") || !root.TryGetProperty("payload", out var meta) ||
                meta.ValueKind != JsonValueKind.Object || !meta.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var session) ||
                !MatchesSessionFile(name, session))
            {
                return null;
            }
            // Spawned agents can replay an entire parent turn in a new rollout.
            if (meta.TryGetProperty("source", out var source) &&
                (source.ValueKind == JsonValueKind.Object && source.TryGetProperty("subagent", out _) ||
                 source.ValueKind == JsonValueKind.String && source.ValueEquals("subagent")))
            {
                return null;
            }
            return id.GetString();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool MatchesSessionFile(string name, Guid session)
    {
        // ChangedFiles already checks the rollout prefix and .jsonl extension.
        // Only the first ID in <session>[_<extra>] identifies the session.
        var stem = Path.GetFileNameWithoutExtension(name.AsSpan());
        var separator = stem.IndexOf('_');
        if (separator >= 0)
        {
            var extra = stem[(separator + 1)..];
            // TryParseExact also accepts whitespace and legacy 0x notation.
            if (!Guid.TryParseExact(extra, "D", out var id) ||
                !extra.Equals(id.ToString("D"), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            stem = stem[..separator];
        }
        return stem.EndsWith($"-{session:D}", StringComparison.OrdinalIgnoreCase);
    }

    private static CodexActivitySignal? ReadEvent(ReadOnlyMemory<byte> line, string session, DateTime startedAtUtc,
        CodexActivitySignal? last, LocalQuestionState? questions, ref (string Turn, long Timestamp)? batch,
        out bool progress, out IReadOnlyList<LocalQuestionMarker> markers)
    {
        progress = false;
        markers = [];
        // Skip ordinary tool inputs, outputs and conversations without parsing their JSON.
        var response = line.Span.IndexOf("\"response_item\""u8) >= 0 &&
            (line.Span.IndexOf("\"request_user_input\""u8) >= 0 ||
             questions?.HasSyncCall == true && line.Span.IndexOf("\"function_call_output\""u8) >= 0 ||
             questions?.Pending == true && line.Span.IndexOf("send_user_message_question_reply"u8) >= 0);
        if (!response && ((line.Span.IndexOf("\"event_msg\""u8) < 0 && line.Span.IndexOf("\"token_usage_record\""u8) < 0) ||
            (line.Span.IndexOf("\"turn_id\""u8) < 0 && line.Span.IndexOf("\"token_count\""u8) < 0)))
        {
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("timestamp", out var time) ||
                time.ValueKind != JsonValueKind.String || !time.TryGetDateTimeOffset(out var timestamp) ||
                !root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var usage = IsType(root, "token_usage_record");
            response = response && IsType(root, "response_item");
            if (!usage && !response && !IsType(root, "event_msg"))
            {
                return null;
            }
            if (usage)
            {
                batch = null;
            }
            if (payload.TryGetProperty("thread_id", out var thread) &&
                (thread.ValueKind != JsonValueKind.String || !thread.ValueEquals(session)))
            {
                return null;
            }
            // Codex records a sampling's turn ID before draining its tools, then
            // emits token_count after they settle. Ignore unpaired quota updates.
            // Neither the token values nor the tool inputs are needed here.
            if (!usage && !response && IsType(payload, "token_count"))
            {
                var prior = batch;
                batch = null;
                return prior is { } marker && marker.Timestamp <= timestamp.UtcTicks &&
                    (!payload.TryGetProperty("turn_id", out var owner) ||
                        owner.ValueKind == JsonValueKind.String && owner.ValueEquals(marker.Turn))
                    ? new(CodexActivitySignalKind.ToolBatchCompleted, session, marker.Turn, timestamp.UtcTicks,
                        timestamp.UtcTicks < startedAtUtc.Ticks)
                    : null;
            }
            progress = response || IsType(payload, "item_completed");
            var start = progress || IsType(payload, "task_started") || IsType(payload, "turn_started");
            if (!usage && !start && !IsType(payload, "task_complete") && !IsType(payload, "turn_complete") &&
                !IsType(payload, "turn_aborted"))
            {
                return null;
            }

            var turn = ReadTurnId(payload, response, last);
            if (turn is null)
            {
                return null;
            }
            if (usage)
            {
                if (thread.ValueKind == JsonValueKind.String)
                {
                    batch = (turn, timestamp.UtcTicks);
                }
                return null;
            }
            if (progress)
            {
                if (response && !(IsType(payload, "message") || IsType(payload, "function_call") ||
                    IsType(payload, "function_call_output")))
                {
                    return null;
                }
                markers = LocalQuestionMarker.Parse(payload);
                if (response && markers.Count == 0)
                {
                    return null;
                }
            }
            var toolCompleted = progress && payload.TryGetProperty("item", out var item) &&
                (IsType(item, "CommandExecution") || IsType(item, "FileChange") ||
                 IsType(item, "McpToolCall") || IsType(item, "DynamicToolCall") ||
                 IsType(item, "FunctionCallOutput"));
            return new(toolCompleted ? CodexActivitySignalKind.ToolCompleted :
                    start ? CodexActivitySignalKind.TurnStarted : CodexActivitySignalKind.TurnStopped,
                session, turn, timestamp.UtcTicks, timestamp.UtcTicks < startedAtUtc.Ticks);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? ReadTurnId(JsonElement payload, bool response, CodexActivitySignal? last)
    {
        var hasTurn = payload.TryGetProperty("turn_id", out var id);
        if (response && payload.TryGetProperty("internal_chat_message_metadata_passthrough", out var meta) &&
            meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("turn_id", out var owner))
        {
            if (hasTurn && (id.ValueKind != JsonValueKind.String || owner.ValueKind != JsonValueKind.String ||
                            !owner.ValueEquals(id.GetString())))
            {
                return null;
            }
            id = owner;
            hasTurn = true;
        }
        // Some CLI rollouts omit the response envelope's turn ID. Only the
        // active turn in this very rollout can own such a call or its output.
        if (!hasTurn)
        {
            return response && last?.Kind == CodexActivitySignalKind.TurnStarted ? last.TurnId : null;
        }
        return id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 and <= 256 } turn &&
            turn.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? turn : null;
    }

    private static bool IsType(JsonElement element, string expected) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("type", out var type) &&
        type.ValueKind == JsonValueKind.String && type.ValueEquals(expected);
}
