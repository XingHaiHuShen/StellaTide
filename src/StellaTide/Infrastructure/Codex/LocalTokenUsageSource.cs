using System.IO;
using System.IO.Enumeration;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using StellaTide.Domain;
using StellaTide.Infrastructure.Windows;

namespace StellaTide.Infrastructure.Codex;

internal sealed class LocalTokenUsageSource(
    string codexHome, TimeZoneInfo? timeZone = null, string? cachePath = null,
    Func<SafeFileHandle, byte[]?>? readRevision = null)
{
    private const long SaveIntervalMs = 120_000;
    private readonly TimeZoneInfo? _timeZone = timeZone;
    private readonly LocalTokenUsageCache? _cache = cachePath is null ? null : new(cachePath);
    private readonly Func<SafeFileHandle, byte[]?> _readRevision = readRevision ?? FileChangeStamp.ReadRevision;
    private string _cacheScope = string.Empty;
    private long _nextSave;
    private bool _cacheDirty;
    private bool _scanning;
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
        FindRecentRollouts(firstDay, lastDay, cancellationToken);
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
                rollout.Index.Prune(firstDay);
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

        return LocalTokenIndex.Summarize(_rollouts.Values.Select(rollout => rollout.Index), firstDay, lastDay);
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
                    return true;
                }
                if (!_rollouts.TryGetValue(file.Name, out var rollout))
                {
                    rollout = new Rollout();
                    _rollouts.Add(file.Name, rollout);
                }
                buffer = _readBuffer ??= new byte[LocalTokenIndex.ReadBufferSize];
                remaining -= ReadRollout(file, rollout, firstDay, localZone, buffer,
                    remaining, cancellationToken);
                scanning |= rollout.Index.Position < file.Length;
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
                    Rollout.Restore(file, entry, firstDay, snapshot.LastDay, _readRevision) is { } rollout)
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

    private void FindRecentRollouts(DateOnly firstDay, DateOnly lastDay, CancellationToken cancellationToken)
    {
        _window.Begin(codexHome, firstDay, lastDay);
        if (firstDay > _firstScannedDay)
        {
            foreach (var (name, prior) in _rollouts)
            {
                if (prior.LastWriteTimeUtc < _window.CutoffUtc && prior.Directory is not null)
                    _window.Remember(Path.Combine(prior.Directory, name), prior.CreationTimeUtc,
                        prior.Observed.Length, prior.Index);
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
            if (!rollout.CanResume(file, stream, before))
            {
                rollout.Index.Reset();
                start = 0;
            }
            rollout.LastWriteTimeUtc = file.LastWriteTimeUtc;
            rollout.CreationTimeUtc = file.CreationTimeUtc;
            rollout.Directory = file.Directory;
            // Leave concurrent appends for the next pass. Never certify a mixed
            // read with the revision of a rewrite that occurred during the scan.
            var available = (int)Math.Min(budget, before.Length - start);
            var consumed = rollout.Index.Read(stream, firstDay, localZone, buffer, available, cancellationToken);
            var after = Observation.Read(stream, _readRevision);
            if (after.Length < before.Length || after.Length == before.Length && !before.MatchesStamp(after))
            {
                rollout.Index.Reset();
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
        return (int)(rollout.Index.Position - start);
    }

    // Length is the observed EOF, even if the scan budget stopped far short of it.
    private readonly record struct Observation(long Length, long Changed, byte[]? Revision)
    {
        public static Observation Read(FileStream stream, Func<SafeFileHandle, byte[]?> readRevision)
        {
            var length = stream.Length;
            return new(length, FileChangeStamp.Read(stream.SafeFileHandle),
                length > LocalTokenIndex.FullySampledLength ? readRevision(stream.SafeFileHandle) : null);
        }

        public bool MatchesStamp(Observation other) =>
            Changed == other.Changed && Revision.AsSpan().SequenceEqual(other.Revision);
    }

    private sealed class Rollout(LocalTokenIndex? index = null)
    {
        public Observation Observed { get; set; }
        public LocalTokenIndex Index { get; } = index ?? new();
        public DateTime LastWriteTimeUtc { get; set; }
        public DateTime CreationTimeUtc { get; set; }
        public string? Directory { get; set; }

        public bool IsUpToDate(RolloutFile file) =>
            Index.Fingerprint is not null && Index.Position == file.Length && Observed.Length == file.Length &&
            LastWriteTimeUtc == file.LastWriteTimeUtc &&
            CreationTimeUtc == file.CreationTimeUtc &&
            Directory == file.Directory;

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

            var restored = new Rollout(new LocalTokenIndex(entry.Length, entry.Sample, entry.Baseline))
            {
                Directory = file.Directory,
                CreationTimeUtc = file.CreationTimeUtc,
                LastWriteTimeUtc = new DateTime(entry.Written, DateTimeKind.Utc),
                Observed = new(entry.Length, entry.Changed, entry.Revision)
            };
            try
            {
                using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.RandomAccess);
                if (!restored.CanResume(file, stream, Observation.Read(stream, readRevision)))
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
                    restored.Index.DailyTokens.Add(day, tokens);
                }
            }
            return restored;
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
                Observed.Changed, Observed.Revision, sample, Index.Baseline, Index.DailyTokens);
        }

        public bool CanResume(RolloutFile file, FileStream stream, Observation current)
        {
            if (Index.Position == 0)
            {
                return true;
            }
            if (CreationTimeUtc != file.CreationTimeUtc ||
                file.LastWriteTimeUtc < LastWriteTimeUtc || current.Changed < Observed.Changed ||
                current.Length < Observed.Length ||
                current.Length == Observed.Length &&
                    (LastWriteTimeUtc != file.LastWriteTimeUtc || !Observed.MatchesStamp(current)))
            {
                return false;
            }

            return Index.MatchesPrefix(stream);
        }
    }
}
