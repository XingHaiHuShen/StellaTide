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
    internal readonly record struct Stamp(ulong Volume, ulong File, ulong High, long Changed, long Fraction = 0)
    {
        internal bool SameFile(Stamp other) => Volume == other.Volume && File == other.File && High == other.High;
    }

    private readonly record struct Metadata(DateTime Created, DateTime Written, long Length);

    private sealed class Transcript
    {
        internal long Seen;
        internal long Visited;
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
            // Revisit the least recently checked folders first. Large or inaccessible
            // transcripts must not keep older conversations outside every pass.
            foreach (var (path, file) in conversations.OrderBy(item => item.File.Visited).Take(FilesPerScan))
            {
                token.ThrowIfCancellationRequested();
                if (remaining < AntigravityTranscriptIndex.MinimumReadBudget) break;
                file.Visited = _scan;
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

    private IEnumerable<AntigravityTranscriptIndex> ActiveIndexes()
    {
        foreach (var file in _files.Values)
        {
            if (file.Index is { } current) yield return current;
            // The same deduplication as for a copied transcript keeps the
            // chart complete without counting the rebuilt prefix twice.
            if (file.PreviousActivity is { } previous) yield return previous;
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
        if (stream.Length != current.Length)
        {
            Forget(file, pending: true);
            return;
        }
        var same = prior == current && file.Stamp == stamp;
        var index = file.Index;
        if (same && index?.Position == current.Length)
        {
            file.Pending = false;
            return;
        }
        var previous = same ? file.PreviousActivity : null;
        if (index is null || !(same || grew && file.Stamp.SameFile(stamp)) || !index.MatchesPrefix(stream))
        {
            if (index is not null) previous = null;
            index = new(collectAnalysis: _modules.Analysis);
        }

        // Do not let cancellation, a short read or a concurrent replacement certify
        // a partially updated index. Charge an interrupted read its full allowance.
        Forget(file, pending: true);
        _summary = null;
        var budget = Math.Min(remaining, AntigravityTranscriptIndex.RolloutByteLimit);
        remaining -= budget;
        buffer ??= new byte[AntigravityTranscriptIndex.ReadBufferSize];
        int consumed;
        try
        {
            consumed = index.Read(stream, _firstDay, zone, buffer, budget, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A switch back to chart-only mode can reuse the verified checkpoint.
            file.PreviousActivity = previous;
            throw;
        }
        remaining += budget - consumed;
        var after = inspect(stream);
        var length = stream.Length;
        if (!stamp.SameFile(after) || length < current.Length || length == current.Length && stamp != after) return;
        file.Index = index;
        file.Stamp = after;
        file.Pending = index.Position < length || length != current.Length;
        if (file.Pending && length == current.Length) file.PreviousActivity = previous;
        var relevant = file.Pending ? lastDay : index.LastIndexedDay;
        if (relevant > file.RelevantThrough) file.RelevantThrough = relevant;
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
