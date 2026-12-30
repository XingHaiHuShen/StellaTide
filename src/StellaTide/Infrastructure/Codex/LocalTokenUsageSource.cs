using System.IO;
using System.IO.Enumeration;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Windows;

namespace StellaTide.Infrastructure.Codex;

internal sealed class LocalTokenUsageSource(
    string codexHome, TimeZoneInfo? timeZone = null, string? cachePath = null,
    Func<SafeFileHandle, byte[]?>? readRevision = null)
{
    private const long SaveIntervalMs = 120_000;
    private const int RechecksPerScan = 16;
    private readonly TimeZoneInfo? _timeZone = timeZone;
    private readonly LocalTokenUsageCache? _cache = cachePath is null ? null : new(cachePath);
    private readonly Func<SafeFileHandle, byte[]?> _readRevision = readRevision ?? FileChangeStamp.ReadRevision;
    private string _cacheScope = string.Empty;
    private long _nextSave;
    private bool _cacheDirty;
    private bool _scanning;
    private bool _collectAnalysis;
    private int _nextRecheck;
    private byte[]? _readBuffer;
    private readonly Dictionary<string, Rollout> _rollouts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RolloutFile> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly LocalTokenLogWindow _window = new();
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
        CancellationToken cancellationToken) =>
        ReadUsage(firstDay, lastDay, includeActivity: true, includeAnalysis: false, cancellationToken).Daily;

    public LocalTokenReading ReadUsage(
        DateOnly firstDay, DateOnly lastDay, bool includeActivity, bool includeAnalysis, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!includeAnalysis) ClearAnalysis();
        if (firstDay > lastDay || !includeActivity && !includeAnalysis) return new(QuotaSource.Codex, [], null);

        var localZone = _timeZone ?? TimeZoneInfo.Local;
        var reset = firstDay < _firstScannedDay || !Equals(_scannedTimeZone, localZone);
        var prune = !reset && firstDay > _firstScannedDay;
        var useCache = includeActivity && _cache is not null;
        FindRecentRollouts(firstDay, lastDay, token);
        if (reset)
        {
            _rollouts.Clear();
            _collectAnalysis = false;
        }
        if (!useCache) _cacheScope = string.Empty;
        else if (reset || _cacheScope.Length == 0)
        {
            var scope = LocalTokenUsageCache.ScopeFor(codexHome, localZone);
            Restore(scope, firstDay, lastDay, token);
            _cacheScope = scope;
            if (!reset) _cacheDirty = true; // Keep work completed while only analysis was enabled.
            _nextSave = 0;
        }
        _firstScannedDay = firstDay;
        _scannedTimeZone = localZone;

        // A sync tool can replace bytes without changing directory metadata.
        // Rotate through completed logs, checking at most 16 samples per tick.
        // Only invalidated files rejoin the normal budgeted scan below.
        var rechecked = 0;
        var position = 0;
        foreach (var (name, rollout) in _rollouts)
        {
            position++;
            // A writer can truncate and regrow a log between enumeration and
            // opening it. A matching sample at open cannot undo that truncation.
            if (!_files.TryGetValue(name, out var file) || file.Length < rollout.Observed.Length)
            {
                _rollouts.Remove(name);
                prune = true;
            }
            else if (includeAnalysis && !_collectAnalysis)
            {
                // A complete daily checkpoint can still feed the chart while we
                // rebuild details from byte zero within the usual scan budget.
                _rollouts[name] = new(new LocalTokenIndex(collectAnalysis: true))
                {
                    Previous = rollout.IsComplete && rollout.SameOrGrowing(file) ? rollout : null
                };
            }
            else if (rollout.Previous is { } previous && !previous.SameOrGrowing(file))
            {
                rollout.Previous = null;
            }
            else if (!reset && position > _nextRecheck && rechecked < RechecksPerScan && rollout.IsUpToDate(file))
            {
                token.ThrowIfCancellationRequested();
                _nextRecheck = position;
                rechecked++;
                if (rollout.Verify(file, _readRevision) == false) _rollouts.Remove(name);
            }
        }
        if (rechecked < RechecksPerScan || _nextRecheck == position) _nextRecheck = 0;
        _collectAnalysis = includeAnalysis;

        var scanning = ReadPending(firstDay, localZone, token);
        if (prune)
        {
            foreach (var rollout in _rollouts.Values)
            {
                rollout.Index.Prune(firstDay);
                rollout.Previous?.Index.Prune(firstDay);
            }
        }

        // Batch appends rather than rewriting the entire index on each five-second tick.
        if (useCache && lastDay.DayNumber - firstDay.DayNumber < TokenActivitySummary.HistoryDays &&
            (prune || _cacheDirty && (Environment.TickCount64 >= _nextSave || _scanning && !scanning)))
        {
            _cacheDirty = !TrySave(firstDay, lastDay, token);
            _nextSave = Environment.TickCount64 + SaveIntervalMs;
        }
        _scanning = scanning;

        token.ThrowIfCancellationRequested();
        var daily = includeActivity
            ? LocalTokenIndex.Summarize(_rollouts.Values.Select(rollout => rollout.Activity.Index), firstDay, lastDay)
            : [];
        if (!includeAnalysis) return new(QuotaSource.Codex, daily, null);
        var indexes = _rollouts.Values.Select(rollout => rollout.Index);
        return new(QuotaSource.Codex, daily, LocalTokenIndex.AnalysisSnapshot(indexes, firstDay, lastDay, scanning));
    }

    // Called by the owning worker, or after it has stopped.
    public void ClearAnalysis()
    {
        if (!_collectAnalysis) return;
        foreach (var (name, rollout) in _rollouts)
        {
            if (rollout.Previous is { } previous) _rollouts[name] = previous;
            else rollout.Index.ClearAnalysis();
        }
        _collectAnalysis = false;
    }

    private bool ReadPending(DateOnly firstDay, TimeZoneInfo localZone, CancellationToken cancellationToken)
    {
        var scanning = false;
        var remaining = LocalTokenIndex.ScanByteLimit;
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
                    // A changed file that did not get a chance to validate its
                    // old prefix must not keep displaying the old checkpoint.
                    if (_rollouts.TryGetValue(file.Name, out var waiting) && waiting.Previous is { } chart &&
                        !chart.IsUpToDate(file) && !waiting.MatchesFile(file))
                        waiting.Previous = null;
                    scanning = true;
                    continue;
                }
                if (!_rollouts.TryGetValue(file.Name, out var rollout))
                {
                    rollout = new Rollout(new LocalTokenIndex(collectAnalysis: _collectAnalysis));
                    _rollouts.Add(file.Name, rollout);
                }
                buffer = _readBuffer ??= new byte[LocalTokenIndex.ReadBufferSize];
                remaining -= ReadRollout(file, rollout, firstDay, localZone, buffer,
                    remaining, cancellationToken);
                if (rollout.IsUpToDate(file)) rollout.Previous = null;
                else scanning = true;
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

    private void Restore(string scope, DateOnly firstDay, DateOnly lastDay, CancellationToken cancellationToken)
    {
        var snapshot = _cache!.Load(scope, firstDay, lastDay);
        if (snapshot is not null)
        {
            foreach (var file in _files.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = _rollouts.GetValueOrDefault(file.Name);
                if (!snapshot.Files.TryGetValue(LocalTokenUsageCache.KeyFor(file.Name), out var entry) ||
                    entry is null || current?.Activity.Index.Position >= entry.Length ||
                    Rollout.Restore(file, entry, firstDay, snapshot.LastDay, _readRevision) is not { } chart)
                    continue;

                // A chart can join a running analysis. Preserve its detail cursor
                // and let the verified chart cover even files still waiting for a turn.
                if (!_collectAnalysis) _rollouts[file.Name] = chart;
                else
                {
                    current ??= new Rollout(new LocalTokenIndex(collectAnalysis: true));
                    current.Previous = chart;
                    _rollouts[file.Name] = current;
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
            if (_rollouts.TryGetValue(file.Name, out var rollout) && rollout.Activity.Checkpoint(file, lastDay) is { } entry)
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

    private void FindRecentRollouts(DateOnly firstDay, DateOnly lastDay, CancellationToken cancellationToken)
    {
        _window.Begin(codexHome, firstDay, lastDay);
        if (firstDay > _firstScannedDay)
        {
            foreach (var (name, rollout) in _rollouts)
            {
                var prior = rollout.Activity;
                if (prior.LastWriteTimeUtc < _window.CutoffUtc && prior.Directory is not null)
                    _window.Remember(Path.Combine(prior.Directory, name), prior.CreationTimeUtc,
                        prior.Observed.Length, rollout.Index);
            }
        }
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
                        return _window.Includes(ref entry);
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
        _window.End();
    }

    private int ReadRollout(
        RolloutFile file,
        Rollout rollout,
        DateOnly firstDay,
        TimeZoneInfo localZone,
        byte[] buffer,
        int budget,
        CancellationToken cancellationToken)
    {
        var start = rollout.Index.Position;
        try
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.SequentialScan);
            var before = Observation.Read(stream, _readRevision);
            if (rollout.Previous is { } previous && !previous.MatchesObservation(file, before))
            {
                rollout.Previous = null;
            }
            if (!rollout.CanResume(file, stream, before))
            {
                rollout.Index.Reset();
                rollout.Previous = null;
                start = 0;
            }
            rollout.LastWriteTimeUtc = file.LastWriteTimeUtc;
            rollout.CreationTimeUtc = file.CreationTimeUtc;
            rollout.Directory = file.Directory;
            // Leave concurrent appends for the next pass. Never certify a mixed
            // read with the revision of a rewrite that occurred during the scan.
            var available = (int)Math.Min(budget, before.Length - start);
            var consumed = rollout.Index.Read(stream, firstDay, localZone, buffer, available, cancellationToken);
            if (rollout.Previous is { } chart && !rollout.Index.CanRetainChart(chart.Index, stream))
                rollout.Previous = null;
            var after = Observation.Read(stream, _readRevision);
            if (after.Length < before.Length || after.Length == before.Length && !before.MatchesStamp(after))
            {
                rollout.Index.Reset();
                rollout.Previous = null;
            }
            else
            {
                rollout.Observed = before;
            }
            return consumed;
        }
        catch (IOException)
        {
            // Preserve any complete events already indexed and retry on the next background scan.
        }
        catch (UnauthorizedAccessException)
        {
        }
        if (rollout.Previous is { } old && !old.IsUpToDate(file)) rollout.Previous = null;
        return (int)(rollout.Index.Position - start);
    }

    // Length is the observed EOF, even if the scan budget stopped far short of it.
    private readonly record struct Observation(long Length, long Changed, byte[]? Revision,
        WindowsFileIdentity? Identity = null)
    {
        public static Observation Read(FileStream stream, Func<SafeFileHandle, byte[]?>? readRevision)
        {
            var length = stream.Length;
            return new(length, FileChangeStamp.Read(stream.SafeFileHandle),
                length > LocalTokenIndex.FullySampledLength ? readRevision?.Invoke(stream.SafeFileHandle) : null,
                WindowsFileIdentity.TryRead(stream.SafeFileHandle));
        }

        public bool MatchesStamp(Observation other) =>
            Changed == other.Changed && Revision.AsSpan().SequenceEqual(other.Revision);
    }

    private sealed class Rollout(LocalTokenIndex index)
    {
        public Observation Observed { get; set; }
        public LocalTokenIndex Index { get; } = index;
        public Rollout? Previous { get; set; }
        public Rollout Activity => Previous ?? this;
        public DateTime LastWriteTimeUtc { get; set; }
        public DateTime CreationTimeUtc { get; set; }
        public string? Directory { get; set; }

        public bool IsComplete => Index.IsCompleteAt(Observed.Length);

        public bool IsUpToDate(RolloutFile file) => IsComplete && MatchesFile(file);

        public bool MatchesFile(RolloutFile file) =>
            Observed.Length == file.Length &&
            LastWriteTimeUtc == file.LastWriteTimeUtc &&
            CreationTimeUtc == file.CreationTimeUtc &&
            Directory == file.Directory;

        public bool SameOrGrowing(RolloutFile file) =>
            MatchesFile(file) || file.Length > Observed.Length && file.LastWriteTimeUtc >= LastWriteTimeUtc &&
            CreationTimeUtc == file.CreationTimeUtc && Directory == file.Directory;

        public static Rollout? Restore(RolloutFile file, LocalTokenUsageCache.Entry entry, DateOnly firstDay,
            DateOnly lastDay, Func<SafeFileHandle, byte[]?> readRevision)
        {
            if (entry is not { Length: > 0, Sample.Length: SHA256.HashSizeInBytes,
                    Baseline.Length: SHA256.HashSizeInBytes, Days.Count: <= TokenActivitySummary.HistoryDays } ||
                entry.Length > file.Length || entry.Created != file.CreationTimeUtc.Ticks ||
                (entry.Length > LocalTokenIndex.FullySampledLength && entry.Revision is not { Length: SHA256.HashSizeInBytes }) ||
                entry.Written <= 0 || entry.Written > DateTime.MaxValue.Ticks ||
                entry.Days.Any(day => day.Key > lastDay || day.Value < 0))
            {
                return null;
            }

            var restored = new Rollout(new LocalTokenIndex(entry.Length, entry.Sample, entry.Baseline, entry.Inherited))
            {
                Directory = file.Directory,
                CreationTimeUtc = file.CreationTimeUtc,
                LastWriteTimeUtc = new DateTime(entry.Written, DateTimeKind.Utc),
                Observed = new(entry.Length, entry.Changed, entry.Revision)
            };
            if (restored.Verify(file, readRevision) != true) return null;

            foreach (var (day, tokens) in entry.Days)
            {
                if (day >= firstDay)
                {
                    restored.Index.DailyTokens.Add(day, tokens);
                }
            }
            return restored;
        }

        // An inaccessible file cannot establish a cache hit. It also cannot
        // disprove a previously verified in-memory count. Retry next rotation.
        public bool? Verify(RolloutFile file, Func<SafeFileHandle, byte[]?> readRevision)
        {
            try
            {
                using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.RandomAccess);
                var current = Observation.Read(stream, Observed.Revision is null ? null : readRevision);
                if (!CanResume(file, stream, current)) return false;
                Observed = Observed with { Identity = current.Identity };
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        public LocalTokenUsageCache.Entry? Checkpoint(RolloutFile file, DateOnly lastDay)
        {
            if (Index.Fingerprint is not { } sample || !IsUpToDate(file) || Index.Position == 0 ||
                (Index.Position > LocalTokenIndex.FullySampledLength && Observed.Revision is null) ||
                Index.HasPartialLine || Index.DailyTokens.Keys.Any(day => day > lastDay))
            {
                return null;
            }
            return new(Index.Position, CreationTimeUtc.Ticks, LastWriteTimeUtc.Ticks,
                Observed.Changed, Observed.Revision, sample, Index.Baseline, Index.Inherited, Index.DailyTokens);
        }

        public bool CanResume(RolloutFile file, FileStream stream, Observation current) =>
            Index.Position == 0 || MatchesObservation(file, current) && Index.MatchesPrefix(stream);

        public bool MatchesObservation(RolloutFile file, Observation current) =>
            CreationTimeUtc == file.CreationTimeUtc && Directory == file.Directory &&
            (Observed.Identity is null || Observed.Identity == current.Identity) &&
            file.LastWriteTimeUtc >= LastWriteTimeUtc && current.Changed >= Observed.Changed &&
            (current.Length > Observed.Length || current.Length == Observed.Length &&
                LastWriteTimeUtc == file.LastWriteTimeUtc && Observed.MatchesStamp(current));
    }
}
