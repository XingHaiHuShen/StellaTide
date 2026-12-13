using System.IO;
using System.Security;
using System.Text.Json;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Settings;

public sealed class ActivityReminderStore(string? path = null) : IActivityReminderStore
{
    private const int MaximumBytes = 1024 * 1024;
    private readonly string _path = Path.GetFullPath(
        path ?? Path.Combine(AppPaths.LocalDataDirectory, "activity-reminders.json"));

    public IReadOnlyList<ActivityReminder> Load()
    {
        try
        {
            if (!File.Exists(_path) || !IsRegularTarget())
            {
                return [];
            }

            using var stream = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return stream.Length > MaximumBytes
                ? []
                : LatestResults(JsonSerializer.Deserialize<ActivityReminder[]>(stream) ?? []);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or SecurityException)
        {
            return [];
        }
    }

    public void Save(IReadOnlyList<ActivityReminder> reminders)
    {
        ArgumentNullException.ThrowIfNull(reminders);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            if (!IsRegularTarget())
            {
                return;
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(LatestResults(reminders));
            if (bytes.Length > MaximumBytes)
            {
                return;
            }

            var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
            var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write);
            try
            {
                using (stream)
                {
                    stream.Write(bytes);
                }
                File.Move(temporary, _path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // The monitor can still manage the current session's reminders in memory.
        }
    }

    private bool IsRegularTarget() =>
        !File.GetAttributes(Path.GetDirectoryName(_path)!).HasFlag(FileAttributes.ReparsePoint) &&
        (!Path.Exists(_path) ||
            (File.GetAttributes(_path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0);

    private static ActivityReminder[] LatestResults(IEnumerable<ActivityReminder> reminders)
    {
        var latest = new Dictionary<string, ActivityReminder>(StringComparer.Ordinal);
        foreach (var entry in reminders)
        {
            if (entry is { Status: CodexTurnStatus.Completed or CodexTurnStatus.Failed, TimestampTicks: > 0 } &&
                entry.TimestampTicks <= DateTime.MaxValue.Ticks &&
                IsIdentifier(entry.SessionId) && IsIdentifier(entry.TurnId) &&
                (!latest.TryGetValue(entry.SessionId, out var prior) || prior.TimestampTicks <= entry.TimestampTicks))
            {
                latest[entry.SessionId] = entry;
            }
        }
        return [.. latest.Values];
    }

    private static bool IsIdentifier(string? value) =>
        value is { Length: > 0 and <= 256 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}
