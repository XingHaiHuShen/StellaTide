using System.IO.Enumeration;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Infrastructure;

// Owned by one Token Activity worker. No file handles or disk cache survive a scan.
internal sealed class MacLocalTokenUsageSource(string? codexHome = null, TimeZoneInfo? timeZone = null)
{
    private readonly Dictionary<string, Indexed> _indexes = new(StringComparer.OrdinalIgnoreCase);
    private DateOnly _firstDay = DateOnly.MaxValue;
    private TimeZoneInfo? _zone;
    private string? _home;
    private byte[]? _buffer;

    private sealed record Indexed(Rollout File, LocalTokenIndex Index);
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

    internal IReadOnlyList<DailyTokenUsage> ReadRecent(DateOnly firstDay, DateOnly lastDay, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (firstDay > lastDay) return [];

        var zone = timeZone ?? TimeZoneInfo.Local;
        var home = codexHome ?? MacActivityPaths.Current().CodexHome;
        var files = FindRollouts(home, firstDay, token);
        if (home != _home || firstDay < _firstDay || !Equals(_zone, zone)) _indexes.Clear();
        foreach (var (name, entry) in _indexes)
        {
            token.ThrowIfCancellationRequested();
            // Do not show an obsolete copy while a fresh scan waits for its byte budget.
            if (!files.TryGetValue(name, out var file) || !file.CanResume(entry.File)) _indexes.Remove(name);
            else if (firstDay > _firstDay) entry.Index.Prune(firstDay);
        }
        _firstDay = firstDay;
        _zone = zone;
        _home = home;

        int remaining = LocalTokenIndex.ScanByteLimit;
        byte[]? buffer = null;
        try
        {
            var pending = files.Where(item => !_indexes.TryGetValue(item.Key, out var entry) ||
                entry.File != item.Value || entry.Index.Position != item.Value.Length);
            foreach (var (name, file) in pending.OrderByDescending(item => item.Value.Written))
            {
                token.ThrowIfCancellationRequested();
                if (remaining == 0) break;
                buffer = _buffer ??= new byte[LocalTokenIndex.ReadBufferSize];
                remaining -= ReadRollout(name, file, zone, buffer, remaining, token);
            }
        }
        finally
        {
            if (buffer != null) Array.Clear(buffer);
        }
        token.ThrowIfCancellationRequested();
        return LocalTokenIndex.Summarize(_indexes.Values.Select(entry => entry.Index), firstDay, lastDay);
    }

    private int ReadRollout(string name, Rollout file, TimeZoneInfo zone, byte[] buffer, int remaining,
        CancellationToken token)
    {
        _indexes.Remove(name, out var prior);
        LocalTokenIndex? index = null;
        long start = 0;
        try
        {
            using var stream = MacActivityFiles.OpenRollout(file.Path);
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
                ? prior.Index : new LocalTokenIndex();
            start = index.Position;
            var consumed = index.Read(stream, _firstDay, zone, buffer, remaining, token);
            _indexes[name] = new(file, index);
            return consumed;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Retry an inaccessible or moving file next time. Already consumed bytes still count.
            return index == null ? 0 : (int)(index.Position - start);
        }
    }

    private static Dictionary<string, Rollout> FindRollouts(string home, DateOnly firstDay, CancellationToken token)
    {
        var files = new Dictionary<string, Rollout>(StringComparer.OrdinalIgnoreCase);
        if (!SafeDirectory(home)) return files;
        var cutoff = firstDay == DateOnly.MinValue ? DateTime.MinValue :
            firstDay.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (var root in new[] { "sessions", "archived_sessions" })
        {
            var path = Path.Combine(home, root);
            if (!SafeDirectory(path)) continue;
            try
            {
                var candidates = new FileSystemEnumerable<FileInfo>(path,
                    static (ref FileSystemEntry entry) => (FileInfo)entry.ToFileSystemInfo(), options)
                {
                    ShouldRecursePredicate = (ref FileSystemEntry entry) => SafeDirectory(entry.ToFullPath()),
                    ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                    {
                        token.ThrowIfCancellationRequested();
                        return !entry.IsDirectory &&
                            entry.FileName.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) &&
                            entry.FileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) &&
                            entry.LastWriteTimeUtc.UtcDateTime >= cutoff;
                    }
                };
                foreach (var file in candidates)
                {
                    if (Describe(file) is not { } candidate) continue;
                    if (!files.TryGetValue(file.Name, out var prior) || candidate.Written > prior.Written ||
                        candidate.Written == prior.Written && candidate.Length > prior.Length)
                        files[file.Name] = candidate;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return files;
    }

    private static Rollout? Describe(FileInfo file)
    {
        try
        {
            Stamp stamp = default;
            if (OperatingSystem.IsMacOS())
            {
                var info = DarwinFile.LStat(file.FullName);
                // Even a warm index must be dropped if the file is no longer safe to read.
                if (!MacActivityFiles.IsRegularUserFile(info)) return null;
                stamp = Stamp.From(info);
            }
            return new(file.FullName, file.CreationTimeUtc, file.LastWriteTimeUtc, file.Length, stamp);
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
