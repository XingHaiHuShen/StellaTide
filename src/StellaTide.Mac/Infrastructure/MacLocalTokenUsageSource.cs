using System.IO.Enumeration;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Infrastructure;

// Owned by one local usage worker. No file handles or disk cache survive a scan.
internal sealed class MacLocalTokenUsageSource(string? codexHome = null, TimeZoneInfo? timeZone = null,
    Func<string, FileStream>? openRollout = null)
{
    private readonly Dictionary<string, Indexed> _indexes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Rollout> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly LocalTokenLogWindow _window = new();
    private readonly EnumerationOptions _options = new()
    {
        RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
    };
    private DateOnly _firstDay = DateOnly.MaxValue;
    private TimeZoneInfo? _zone;
    private string? _home;
    private byte[]? _buffer;
    private bool _collectAnalysis;

    private sealed record Indexed(Rollout File, LocalTokenIndex Index, LocalTokenIndex? Previous = null)
    {
        public LocalTokenIndex Activity => Previous ?? Index;
    }
    private readonly record struct Stamp(int Device, ulong Inode, long Seconds, long Nanoseconds)
    {
        internal static Stamp From(DarwinFile.StatData file) =>
            new(file.Device, file.Inode, file.ChangeSeconds, file.ChangeNanoseconds);
    }

    private readonly record struct Rollout(string Path, DateTime Created, DateTime Written, long Length, Stamp Stamp)
    {
        // A partially indexed file may still have unread bytes on an unchanged scan.
        // Only resume a changed file when the same file grew and its prefix still matches.
        internal bool CanResume(Rollout prior) => this == prior ||
            Path == prior.Path && Created == prior.Created && Stamp.Device == prior.Stamp.Device &&
            Stamp.Inode == prior.Stamp.Inode && Written >= prior.Written && Length > prior.Length;
    }

    internal IReadOnlyList<DailyTokenUsage> ReadRecent(DateOnly firstDay, DateOnly lastDay, CancellationToken token) =>
        ReadUsage(firstDay, lastDay, includeActivity: true, includeAnalysis: false, token).Daily;

    internal LocalTokenReading ReadUsage(
        DateOnly firstDay, DateOnly lastDay, bool includeActivity, bool includeAnalysis, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!includeAnalysis) ClearAnalysis();
        if (firstDay > lastDay || !includeActivity && !includeAnalysis) return new(QuotaSource.Codex, [], null);

        var zone = timeZone ?? TimeZoneInfo.Local;
        var home = codexHome ?? MacActivityPaths.Current().CodexHome;
        if (home != _home || firstDay < _firstDay || !Equals(_zone, zone)) _indexes.Clear();
        _window.Begin(home, firstDay, lastDay);
        if (firstDay > _firstDay)
        {
            foreach (var entry in _indexes.Values)
            {
                var file = entry.File;
                if (file.Written < _window.CutoffUtc)
                    _window.Remember(file.Path, file.Created, file.Length, entry.Index);
            }
        }
        FindRollouts(home, token);
        _window.End();
        foreach (var (name, entry) in _indexes)
        {
            token.ThrowIfCancellationRequested();
            // Do not show an obsolete copy while a fresh scan waits for its byte budget.
            if (!_files.TryGetValue(name, out var file) || !file.CanResume(entry.File)) _indexes.Remove(name);
            else if (firstDay > _firstDay)
            {
                entry.Index.Prune(firstDay);
                entry.Previous?.Prune(firstDay);
            }
        }
        if (includeAnalysis && !_collectAnalysis)
        {
            // The chart may use verified counts until the same file's details have caught up.
            foreach (var (name, entry) in _indexes)
            {
                var previous = entry.Index.IsCompleteAt(entry.File.Length) ? entry.Index : null;
                _indexes[name] = new(entry.File, new LocalTokenIndex(collectAnalysis: true), previous);
            }
        }
        _collectAnalysis = includeAnalysis;
        _firstDay = firstDay;
        _zone = zone;
        _home = home;

        int remaining = LocalTokenIndex.ScanByteLimit;
        var scanning = false;
        byte[]? buffer = null;
        try
        {
            var pending = _files.Where(item => !_indexes.TryGetValue(item.Key, out var entry) ||
                entry.File != item.Value || entry.Index.Position != item.Value.Length);
            foreach (var (name, file) in pending.OrderByDescending(item => item.Value.Written))
            {
                token.ThrowIfCancellationRequested();
                if (remaining == 0)
                {
                    if (_indexes.TryGetValue(name, out var waiting) && waiting.Previous != null && waiting.File != file)
                        _indexes[name] = waiting with { Previous = null };
                    scanning = true;
                    continue;
                }
                buffer = _buffer ??= new byte[LocalTokenIndex.ReadBufferSize];
                remaining -= ReadRollout(name, file, zone, buffer, remaining, token);
                scanning |= !_indexes.TryGetValue(name, out var entry) || entry.Index.Position != entry.File.Length;
            }
        }
        finally
        {
            if (buffer != null) Array.Clear(buffer);
            _files.Clear();
        }
        token.ThrowIfCancellationRequested();
        var daily = includeActivity
            ? LocalTokenIndex.Summarize(_indexes.Values.Select(entry => entry.Activity), firstDay, lastDay)
            : [];
        if (!includeAnalysis) return new(QuotaSource.Codex, daily, null);
        var indexes = _indexes.Values.Select(entry => entry.Index);
        return new(QuotaSource.Codex, daily, LocalTokenIndex.AnalysisSnapshot(indexes, firstDay, lastDay, scanning));
    }

    // Called by the owning worker, or after it has stopped.
    internal void ClearAnalysis()
    {
        if (!_collectAnalysis) return;
        foreach (var (name, entry) in _indexes)
        {
            if (entry.Previous is { } previous) _indexes[name] = new(entry.File, previous);
            else entry.Index.ClearAnalysis();
        }
        _collectAnalysis = false;
    }

    private int ReadRollout(string name, Rollout file, TimeZoneInfo zone, byte[] buffer, int remaining,
        CancellationToken token)
    {
        _indexes.Remove(name, out var prior);
        LocalTokenIndex? index = null;
        long start = 0;
        try
        {
            using var stream = (openRollout ?? MacActivityFiles.OpenRollout)(file.Path);
            if (OperatingSystem.IsMacOS())
            {
                // The log can grow between enumeration and open. Defer a different inode.
                var opened = Stamp.From(DarwinFile.Stat(stream.SafeFileHandle));
                if (opened.Device != file.Stamp.Device || opened.Inode != file.Stamp.Inode) return 0;
                if (opened != file.Stamp)
                    file = file with
                    {
                        Stamp = opened, Length = stream.Length, Written = File.GetLastWriteTimeUtc(stream.SafeFileHandle)
                    };
            }
            index = prior != null && file.CanResume(prior.File) && prior.Index.MatchesPrefix(stream)
                ? prior.Index : new LocalTokenIndex(collectAnalysis: _collectAnalysis);
            start = index.Position;
            var consumed = index.Read(stream, _firstDay, zone, buffer, remaining, token);
            var previous = prior?.Previous is { } chart && prior.Index == index &&
                index.CanRetainChart(chart, stream) ? chart : null;
            _indexes[name] = new(file, index, previous);
            return consumed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Preserve the last verified file stamp, never the interrupted read's
            // newer one. The next pass must recheck growth and the chart prefix.
            if (prior != null && index == prior.Index)
            {
                if (index.Position == start && index.IsCompleteAt(prior.File.Length)) _indexes[name] = prior;
                else if (prior.Previous is { } chart)
                    _indexes[name] = new(prior.File, new LocalTokenIndex(collectAnalysis: true), chart);
            }
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Retry an inaccessible or moving file next time. Already consumed bytes still count.
            return index == null ? 0 : (int)(index.Position - start);
        }
    }

    private void FindRollouts(string home, CancellationToken token)
    {
        _files.Clear();
        if (!SafeDirectory(home)) return;
        foreach (var root in new[] { "sessions", "archived_sessions" })
        {
            var path = Path.Combine(home, root);
            if (!SafeDirectory(path)) continue;
            try
            {
                var candidates = new FileSystemEnumerable<(string Name, Rollout File)?>(path, Describe, _options)
                {
                    ShouldRecursePredicate = (ref FileSystemEntry entry) => SafeDirectory(entry.ToFullPath()),
                    ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                    {
                        token.ThrowIfCancellationRequested();
                        return _window.Includes(ref entry);
                    }
                };
                foreach (var candidate in candidates)
                {
                    if (candidate is not { } current) continue;
                    var (name, file) = current;
                    if (!_files.TryGetValue(name, out var prior) || file.Written > prior.Written ||
                        file.Written == prior.Written && file.Length > prior.Length)
                        _files[name] = file;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private (string Name, Rollout File)? Describe(ref FileSystemEntry entry)
    {
        try
        {
            // Reuse only the strings. The active and archived copies can have
            // the same name, and the volume can be case-sensitive.
            var names = _indexes.GetAlternateLookup<ReadOnlySpan<char>>();
            string path;
            if (names.TryGetValue(entry.FileName, out var name, out var prior) &&
                entry.FileName.SequenceEqual(name) &&
                entry.Directory.SequenceEqual(Path.GetDirectoryName(prior.File.Path.AsSpan())))
            {
                path = prior.File.Path;
            }
            else
            {
                name = entry.FileName.ToString();
                path = entry.ToFullPath();
            }
            Stamp stamp = default;
            if (OperatingSystem.IsMacOS())
            {
                var info = DarwinFile.LStat(path);
                // Even a warm index must be dropped if the file is no longer safe to read.
                if (!MacActivityFiles.IsRegularUserFile(info)) return null;
                stamp = Stamp.From(info);
            }
            return (name, new(path, entry.CreationTimeUtc.UtcDateTime, entry.LastWriteTimeUtc.UtcDateTime, entry.Length, stamp));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool SafeDirectory(string path)
    {
        try
        {
            MacActivityDirectory.CheckPath(path);
            return Directory.Exists(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
