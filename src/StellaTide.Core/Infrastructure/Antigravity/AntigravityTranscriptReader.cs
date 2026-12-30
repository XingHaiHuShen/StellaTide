using System.Security;
using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Antigravity;

// A single worker owns this reader. The host validates the open file and supplies
// its volume, identity and change time without exposing native APIs to Core.
internal sealed class AntigravityTranscriptReader(
    string userHome, Func<string, FileStream> open, Func<FileStream, AntigravityTranscriptReader.Stamp> inspect,
    Action<string>? checkDirectory = null, Func<TimeZoneInfo>? timeZone = null)
{
    internal const int FilesPerScan = 128;
    // Verify the index and checkpoint, save the digest and recheck both on a concurrent append.
    private const int CheckAllowance = 5 * AntigravityTranscriptIndex.FullPrefixLimit;

    internal readonly record struct Stamp(ulong Volume, ulong File, ulong High, long Changed, long Fraction = 0)
    {
        internal bool SameFile(Stamp other) => Volume == other.Volume && File == other.File && High == other.High;
    }

    private readonly record struct Metadata(DateTime Created, DateTime Written, long Length);

    private sealed class Transcript
    {
        internal long Seen;
        internal long Visited;
        internal bool Grew;
        internal bool Pending = true;
        internal Metadata? Observed;
        internal Stamp Stamp;
        internal DateOnly RelevantThrough;
        internal AntigravityTranscriptIndex? Index;
        internal AntigravityTranscriptIndex? PreviousActivity;
    }

    private readonly Dictionary<Guid, Transcript> _files = [];
    private readonly string _brain = Path.Combine(userHome, ".gemini", "antigravity", "brain");
    private long _scan;
    private DateOnly _firstDay;
    private DateOnly _lastDay;
    private TimeZoneInfo? _zone;
    private TokenModules _modules;
    private LocalTokenReading? _summary;

    internal void Clear()
    {
        _files.Clear();
        _scan = 0;
        _firstDay = default;
        _lastDay = default;
        _modules = default;
        _summary = null;
        _zone = null;
    }

    internal LocalTokenReading ReadUsage(
        DateOnly firstDay, DateOnly lastDay, bool includeActivity, bool includeAnalysis, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!includeActivity && !includeAnalysis || firstDay > lastDay || !Path.IsPathFullyQualified(_brain))
        {
            Clear();
            return Empty(lastDay, includeAnalysis);
        }
        if (lastDay.DayNumber - firstDay.DayNumber >= TokenActivitySummary.HistoryDays)
            firstDay = lastDay.AddDays(1 - TokenActivitySummary.HistoryDays);

        var zone = timeZone?.Invoke() ?? TimeZoneInfo.Local;
        if (firstDay < _firstDay || !Equals(zone, _zone)) InvalidateCounts();
        Prepare(firstDay, lastDay, new(includeActivity, includeAnalysis), token);
        _zone = zone;

        List<(string Path, Transcript File)> conversations;
        try
        {
            conversations = FindConversations(token);
        }
        catch (Exception error) when (IsFileError(error))
        {
            var missing = IsMissing(error);
            if (missing) Clear();
            else InvalidateCounts();
            return Empty(lastDay, includeAnalysis, partial: !missing);
        }

        var remaining = AntigravityTranscriptIndex.ScanByteLimit;
        byte[]? buffer = null;
        try
        {
            foreach (var (path, file) in ScanOrder(conversations))
            {
                token.ThrowIfCancellationRequested();
                if (remaining < AntigravityTranscriptIndex.MinimumReadBudget + CheckAllowance) break;
                file.Visited = _scan;
                file.Grew = false;
                try
                {
                    Scan(path, file, lastDay, zone, ref buffer, ref remaining, token);
                }
                catch (Exception error) when (IsFileError(error))
                {
                    var missing = IsMissing(error);
                    // A temporary access failure invalidates the counts, but an old
                    // timestamp must not hide a previously observed append on retry.
                    if (missing)
                    {
                        file.Observed = null;
                        file.RelevantThrough = default;
                    }
                    Forget(file, pending: !missing);
                }
            }
        }
        finally
        {
            if (buffer is not null) Array.Clear(buffer);
        }
        token.ThrowIfCancellationRequested();
        _summary ??= AntigravityTranscriptIndex.SummarizeUsage(
            ActiveIndexes(), firstDay, lastDay, includeActivity, includeAnalysis, token);
        return _summary.Analysis is { } analysis && _files.Values.Any(file => file.Pending)
            ? _summary with { Analysis = analysis with { IsPartial = true, MissingThrough = null } } : _summary;
    }

    private IEnumerable<(string Path, Transcript File)> ScanOrder(List<(string Path, Transcript File)> conversations)
    {
        var oldest = conversations.OrderBy(item => item.File.Visited).Take(FilesPerScan);
        if (conversations.Count <= FilesPerScan) return oldest;

        // A long-lived writer may leave the write time unchanged. Confirmed
        // growth takes precedence for one pass, then idle files rotate again.
        // Two large files can consume at most a quarter of the byte budget.
        var recent = conversations
            .Where(item => item.File.RelevantThrough.DayNumber >= _lastDay.DayNumber - 1)
            .OrderByDescending(item => item.File.Grew && item.File.Visited == _scan - 1)
            .ThenByDescending(item => item.File.Observed?.Written)
            .ThenBy(item => item.File.Visited)
            .Take(2).ToArray();
        return recent.Concat(oldest.Where(item => !recent.Contains(item))).Take(FilesPerScan);
    }

    private void Prepare(DateOnly firstDay, DateOnly lastDay, TokenModules modules, CancellationToken token)
    {
        if (_lastDay != lastDay || _firstDay != firstDay || _modules != modules) _summary = null;
        if (firstDay > _firstDay || _modules != modules)
        {
            foreach (var file in _files.Values)
            {
                if (token.IsCancellationRequested)
                {
                    Clear();
                    token.ThrowIfCancellationRequested();
                }
                if (firstDay > _firstDay)
                {
                    file.Index?.Prune(firstDay);
                    file.PreviousActivity?.Prune(firstDay);
                }
                if (!modules.Analysis)
                {
                    if (file.PreviousActivity is { } activity)
                    {
                        file.Index = activity;
                        file.Pending = false;
                    }
                    else if (_modules.Analysis) file.Index?.ClearAnalysis();
                    file.PreviousActivity = null;
                }
                else if (!_modules.Analysis && file.Index is not null)
                {
                    // Totals alone cannot recover the breakdown. Retain only a verified
                    // chart checkpoint while the same transcript is reread in bounded passes.
                    if (modules.Activity && !file.Pending) file.PreviousActivity = file.Index;
                    file.Index = null;
                    file.Pending = true;
                }
                else if (!modules.Activity) file.PreviousActivity = null;
            }
        }
        _firstDay = firstDay;
        _lastDay = lastDay;
        _modules = modules;
    }

    private IEnumerable<(AntigravityTranscriptIndex Index, AntigravityTranscriptIndex? Checkpoint)> ActiveIndexes()
    {
        foreach (var file in _files.Values)
        {
            if (file.Index is { } current) yield return (current, file.PreviousActivity);
            if (file.PreviousActivity is { } previous) yield return (previous, null);
        }
    }

    private List<(string Path, Transcript File)> FindConversations(CancellationToken token)
    {
        _scan++;
        var conversations = new List<(string, Transcript)>();
        if (!AntigravityLocator.CheckDirectories(_brain, RealDirectory) || !RealDirectory(_brain))
            throw new SecurityException();
        checkDirectory?.Invoke(_brain);

        // Google's hook metadata documents a UUID and this exact App layout.
        // Do not search CLI/IDE trees, artifacts, configuration or other log files.
        foreach (var path in Directory.EnumerateDirectories(_brain))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name.Length != 36 || !Guid.TryParseExact(name, "D", out var id)) continue;
            if (!_files.TryGetValue(id, out var file)) _files.Add(id, file = new());
            if (file.Seen == _scan) continue;
            file.Seen = _scan;
            conversations.Add((path, file));
        }
        foreach (var (id, file) in _files)
        {
            token.ThrowIfCancellationRequested();
            if (file.Seen == _scan) continue;
            if (file.Index is not null || file.PreviousActivity is not null) _summary = null;
            _files.Remove(id);
        }
        return conversations;
    }

    private void Scan(string folder, Transcript file, DateOnly lastDay, TimeZoneInfo zone, ref byte[]? buffer,
        ref int remaining, CancellationToken token)
    {
        var generated = Path.Combine(folder, ".system_generated");
        var logs = Path.Combine(generated, "logs");
        if (!RealDirectory(folder) || !RealDirectory(generated) || !RealDirectory(logs))
            throw new SecurityException();
        checkDirectory?.Invoke(logs);
        var info = new FileInfo(Path.Combine(logs, "transcript.jsonl"));
        if ((File.GetAttributes(info.FullName) &
            (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new SecurityException();

        var current = new Metadata(info.CreationTimeUtc, info.LastWriteTimeUtc, info.Length);
        var prior = file.Observed;
        var grew = prior is { } old && current.Created == old.Created && current.Length > old.Length;
        file.Observed = current;
        if (grew) file.RelevantThrough = lastDay;
        else if (prior?.Created != current.Created || prior?.Length > current.Length) file.RelevantThrough = default;

        // Older files supply directory metadata only. A long-lived writer can
        // append a current step before the OS updates the modification time.
        var cutoff = _firstDay == DateOnly.MinValue ? DateTime.MinValue :
            _firstDay.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        if (current.Written < cutoff && file.RelevantThrough < _firstDay)
        {
            Forget(file, pending: false);
            return;
        }

        using var stream = open(info.FullName);
        var stamp = inspect(stream);
        var openedLength = stream.Length;
        if (openedLength < current.Length)
        {
            Forget(file, pending: true);
            return;
        }
        // A busy writer can append between enumeration and open. Use the
        // checked handle's boundary and still require identity and prefix matches.
        var same = prior == current && file.Stamp == stamp && openedLength == current.Length;
        if (openedLength > current.Length)
        {
            // An observed truncation still invalidates the earlier index, even
            // if the writer has already grown the file past the previous EOF.
            grew |= prior is { } before && current.Created == before.Created && current.Length == before.Length;
            current = current with { Length = openedLength, Written = File.GetLastWriteTimeUtc(stream.SafeFileHandle) };
            file.Observed = current;
            if (grew) file.RelevantThrough = lastDay;
        }
        var index = file.Index;
        if (same && index?.Position == current.Length)
        {
            file.Pending = false;
            return;
        }

        var budget = Math.Min(remaining, AntigravityTranscriptIndex.RolloutByteLimit);
        remaining -= budget;
        buffer ??= new byte[AntigravityTranscriptIndex.ReadBufferSize];
        var buffered = openedLength <= AntigravityTranscriptIndex.FullPrefixLimit ? (int)openedLength : 0;
        if (buffered > 0)
        {
            // Verify, parse just the new bytes and hash the same snapshot.
            stream.Position = 0;
            stream.ReadExactly(buffer.AsSpan(0, buffered));
            budget -= buffered;
        }
        var append = grew && file.Stamp.SameFile(stamp);
        var previous = file.PreviousActivity;
        if (!same && (!append || !Matches(previous, stream, buffer, ref budget, buffered))) previous = null;
        if (index is null || !(same || append) || !Matches(index, stream, buffer, ref budget, buffered))
        {
            if (index is not null) previous = null;
            index = new(collectAnalysis: _modules.Analysis);
        }

        // Only a complete, verified prefix can reuse the cross-file summary.
        // Keep it detached until the appended bytes and final stamp both check out.
        var reusable = append && !file.Pending && file.PreviousActivity is null &&
            index == file.Index && index.Position == prior?.Length ? _summary : null;
        // Do not let cancellation, a short read or a concurrent replacement certify
        // a partially updated index. Charge an interrupted read its full allowance.
        Forget(file, pending: true);
        _summary = null;
        try
        {
            // Reserve for the new digest and both possible post-read checks.
            // A small snapshot already paid for the parse and its digest.
            var reserve = 2 * AntigravityTranscriptIndex.FullPrefixLimit + (previous?.PrefixBytes ?? 0);
            var (consumed, changed) = index.Read(stream, _firstDay, zone, buffer, budget - reserve, token, buffered);
            if (buffered == 0) budget -= consumed + index.PrefixBytes;
            remaining += budget;
            if (changed) reusable = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A switch back to chart-only mode can reuse the verified checkpoint.
            if (previous is not null) file.Observed = prior;
            file.PreviousActivity = previous;
            throw;
        }
        var after = inspect(stream);
        var length = stream.Length;
        if (!stamp.SameFile(after) || length < current.Length || length == current.Length && stamp != after) return;
        // A concurrent append also requires rechecking the old chart's longer
        // prefix. Never publish a mixed read after a detectable rewrite.
        if (length > current.Length && !Matches(index, stream, buffer, ref remaining)) return;
        file.Grew = grew || length > current.Length;
        file.Index = index;
        file.Stamp = after;
        file.Pending = index.Position < length || length != current.Length;
        if (!file.Pending) _summary = reusable;
        else if (previous is not null && index.Position < previous.Position &&
                 (length == current.Length || Matches(previous, stream, buffer, ref remaining)))
            file.PreviousActivity = previous;
        var relevant = file.Pending ? lastDay : index.LastIndexedDay;
        if (relevant > file.RelevantThrough) file.RelevantThrough = relevant;
    }

    private static bool Matches(AntigravityTranscriptIndex? index, Stream stream, byte[] buffer,
        ref int remaining, int buffered = 0)
    {
        if (index is null) return false;
        if (buffered == 0) remaining -= index.PrefixBytes;
        return index.MatchesPrefix(stream, buffer, buffered);
    }

    private void Forget(Transcript file, bool pending)
    {
        if (file.Index is not null || file.PreviousActivity is not null) _summary = null;
        file.Index = null;
        file.PreviousActivity = null;
        file.Pending = pending;
    }

    // A new time zone or an expanded date range needs fresh event dates.
    // Keep the observation that allowed a growing, old-timestamp file to be read.
    private void InvalidateCounts()
    {
        foreach (var file in _files.Values) Forget(file, pending: true);
        _summary = null;
    }

    private static bool RealDirectory(string path) =>
        (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private static bool IsMissing(Exception error) => error is FileNotFoundException or DirectoryNotFoundException;
    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException or SecurityException;
    private static LocalTokenReading Empty(DateOnly day, bool analysis, bool partial = false) =>
        new(QuotaSource.Antigravity, [], analysis ? new(QuotaSource.Antigravity, UsageAnalysisScope.Local, day, [], partial) : null);
}
