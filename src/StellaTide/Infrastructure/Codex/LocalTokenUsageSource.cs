using System.IO;
using System.IO.Enumeration;
using System.Security.Cryptography;
using StellaTide.Domain;
using StellaTide.Infrastructure.Windows;

namespace StellaTide.Infrastructure.Codex;

internal sealed class LocalTokenUsageSource(string codexHome, TimeZoneInfo? timeZone = null, string? cachePath = null)
{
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
        var start = rollout.Index.Position;
        try
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.SequentialScan);
            if (!rollout.CanResume(file, stream))
            {
                rollout.Index.Reset();
                start = 0;
            }
            rollout.LastWriteTimeUtc = file.LastWriteTimeUtc;
            rollout.CreationTimeUtc = file.CreationTimeUtc;
            rollout.Directory = file.Directory;
            rollout.Index.Read(stream, firstDay, localZone, buffer, budget, cancellationToken);
            rollout.CaptureChangeStamp(stream);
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

    private sealed class Rollout(LocalTokenIndex? index = null)
    {
        private long _changed;
        public LocalTokenIndex Index { get; } = index ?? new();
        public DateTime LastWriteTimeUtc { get; set; }
        public DateTime CreationTimeUtc { get; set; }
        public string? Directory { get; set; }

        public bool IsUpToDate(RolloutFile file) =>
            Index.Position == file.Length &&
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

            var restored = new Rollout(new LocalTokenIndex(entry.Length, entry.Sample, entry.Baseline))
            {
                Directory = file.Directory,
                CreationTimeUtc = file.CreationTimeUtc,
                LastWriteTimeUtc = new DateTime(entry.Written, DateTimeKind.Utc),
                _changed = entry.Changed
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
                    restored.Index.DailyTokens.Add(day, tokens);
                }
            }
            return restored;
        }

        public LocalTokenUsageCache.Entry? Checkpoint(RolloutFile file, DateOnly lastDay)
        {
            if (Index.Fingerprint is not { } sample || !IsUpToDate(file) || Index.Position == 0 ||
                Index.HasPartialLine || Index.DailyTokens.Keys.Any(day => day > lastDay))
            {
                return null;
            }
            return new(Index.Position, CreationTimeUtc.Ticks, LastWriteTimeUtc.Ticks, _changed, sample,
                Index.Baseline, Index.DailyTokens);
        }

        public bool CanResume(RolloutFile file, FileStream stream)
        {
            if (Index.Position == 0)
            {
                return true;
            }
            var length = stream.Length;
            var changed = FileChangeStamp.Read(stream.SafeFileHandle);
            if (CreationTimeUtc != file.CreationTimeUtc ||
                file.LastWriteTimeUtc < LastWriteTimeUtc || changed < _changed ||
                length == Index.Position && (LastWriteTimeUtc != file.LastWriteTimeUtc || _changed != changed))
            {
                return false;
            }

            return Index.MatchesPrefix(stream);
        }

        public void CaptureChangeStamp(FileStream stream) => _changed = FileChangeStamp.Read(stream.SafeFileHandle);
    }
}
