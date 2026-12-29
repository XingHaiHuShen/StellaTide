using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Codex;

// A disposable index of completed rollouts. Cache keys never supply paths to open.
internal sealed class LocalTokenUsageCache(string path)
{
    // Older daily totals could include snapshots copied from another thread.
    private const int FormatVersion = 3;
    private const int MaximumBytes = 4 * 1024 * 1024;
    internal const int MaximumEntries = 4096;
    private readonly string _path = Path.GetFullPath(path);

    internal sealed record Entry(long Length, long Created, long Written, long Changed, byte[]? Revision,
        byte[] Sample, byte[] Baseline, bool? Inherited, Dictionary<DateOnly, long> Days);

    internal sealed record Snapshot(int Version, string Scope, DateOnly FirstDay, DateOnly LastDay,
        Dictionary<string, Entry> Files);

    public static string ScopeFor(string home, TimeZoneInfo zone) =>
        Digest(Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)).ToUpperInvariant() + "\0" +
            zone.ToSerializedString());

    public static string KeyFor(string fileName) => Digest(fileName.ToUpperInvariant());

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public Snapshot? Load(string scope, DateOnly firstDay, DateOnly lastDay)
    {
        try
        {
            if (!File.Exists(_path) || !IsRegularTarget())
            {
                return null;
            }

            using var stream = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= SHA256.HashSizeInBytes or > MaximumBytes)
            {
                return null;
            }
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            var payload = bytes.AsSpan(SHA256.HashSizeInBytes);
            if (!bytes.AsSpan(0, SHA256.HashSizeInBytes).SequenceEqual(SHA256.HashData(payload)))
            {
                return null;
            }

            var snapshot = JsonSerializer.Deserialize<Snapshot>(payload);
            if (snapshot is not { Version: FormatVersion, Files.Count: <= MaximumEntries } ||
                snapshot.Scope != scope || snapshot.FirstDay > firstDay || snapshot.LastDay > lastDay ||
                snapshot.LastDay < firstDay || snapshot.LastDay.DayNumber - snapshot.FirstDay.DayNumber >= TokenActivitySummary.HistoryDays)
            {
                return null;
            }
            return snapshot;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException)
        {
            return null;
        }
    }

    public bool TrySave(string scope, DateOnly firstDay, DateOnly lastDay, Dictionary<string, Entry> entries)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            if (!IsRegularTarget())
            {
                return false;
            }

            var payload = JsonSerializer.SerializeToUtf8Bytes(new Snapshot(FormatVersion, scope, firstDay, lastDay, entries));
            if (payload.Length > MaximumBytes - SHA256.HashSizeInBytes)
            {
                return false;
            }
            var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
            var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write);
            try
            {
                using (stream)
                {
                    stream.Write(SHA256.HashData(payload));
                    stream.Write(payload);
                }
                File.Move(temporary, _path, overwrite: true);
                return true;
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Local counts remain available even when the optional index cannot be saved.
            return false;
        }
    }

    private bool IsRegularTarget() =>
        !File.GetAttributes(Path.GetDirectoryName(_path)!).HasFlag(FileAttributes.ReparsePoint) &&
        (!Path.Exists(_path) ||
            (File.GetAttributes(_path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0);
}
