using System.IO.Enumeration;

namespace StellaTide.Infrastructure.Codex;

// A long-lived writer can append to an old session before its modification
// time advances. Observe only directory metadata until we actually see growth.
internal sealed class LocalTokenLogWindow
{
    private readonly Dictionary<string, Observation> _old = new(StringComparer.Ordinal);
    private readonly record struct Observation(DateTime Created, long Length, DateOnly GrewOn, long Scan);
    private string _home = "";
    private DateOnly _firstDay;
    private DateOnly _today;
    private long _scan;
    private int _seen;

    internal DateTime CutoffUtc { get; private set; }

    internal void Begin(string home, DateOnly firstDay, DateOnly today)
    {
        if (_home != home) _old.Clear();
        _home = home;
        _scan++;
        _seen = 0;
        _firstDay = firstDay;
        _today = today;
        // Allow for UTC offsets. The token event itself determines the local day.
        CutoffUtc = firstDay == DateOnly.MinValue ? DateTime.MinValue :
            firstDay.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
    }

    // At midnight a previously recent log can cross the cutoff. Seed it with
    // the last observed length, including any still-relevant daily counts.
    internal void Remember(string path, DateTime created, long length, LocalTokenIndex index)
    {
        var last = index.Position < length ? _today : index.DailyTokens.Keys.DefaultIfEmpty().Max();
        _old.TryAdd(Relative(path).ToString(), new(created, length, last, _scan - 1));
    }

    private ReadOnlySpan<char> Relative(ReadOnlySpan<char> path) =>
        path.StartsWith(_home, StringComparison.Ordinal) ? path[_home.Length..] : path;

    internal bool Includes(ref FileSystemEntry file)
    {
        if (file.IsDirectory || !file.FileName.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) ||
            !file.FileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) return false;
        if (file.LastWriteTimeUtc.UtcDateTime >= CutoffUtc) return true;

        // Active and archived copies can share a filename. Do not compare their
        // lengths or allocate another full path on every five-second scan.
        Span<char> buffer = stackalloc char[512];
        ReadOnlySpan<char> path = Path.TryJoin(Relative(file.Directory), file.FileName, buffer, out var length)
            ? buffer[..length] : Relative(file.ToFullPath());
        var paths = _old.GetAlternateLookup<ReadOnlySpan<char>>();
        var created = file.CreationTimeUtc.UtcDateTime;
        DateOnly grewOn = default;
        if (paths.TryGetValue(path, out var prior) && prior.Created == created && file.Length >= prior.Length)
        {
            grewOn = file.Length > prior.Length ? _today : prior.GrewOn;
        }
        if (prior.Scan != _scan) _seen++;
        paths[path] = new(created, file.Length, grewOn, _scan);
        return grewOn >= _firstDay;
    }

    internal void End()
    {
        if (_seen == _old.Count) return;
        foreach (var (path, observation) in _old)
            if (observation.Scan != _scan) _old.Remove(path);
    }
}
