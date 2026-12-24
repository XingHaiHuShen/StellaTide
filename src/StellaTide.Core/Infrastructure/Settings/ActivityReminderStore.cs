using System.IO;
using System.Security;
using System.Text.Json;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Settings;

public sealed class ActivityReminderStore(string path, Func<string, FileStream>? openRead = null) : IActivityReminderStore
{
    private const int MaximumBytes = 1024 * 1024;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
    private readonly string _path = Path.GetFullPath(path);

    public IReadOnlyList<ActivityReminder> Load()
    {
        try
        {
            if (!File.Exists(_path) || !IsRegularTarget())
            {
                return [];
            }

            using var stream = openRead is null
                ? File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)
                : openRead(_path);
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
            var directory = Path.GetDirectoryName(_path)!;
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, PrivateDirectory);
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
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
            var stream = new FileStream(temporary, options);
            try
            {
                using (stream)
                {
                    stream.Write(bytes);
                }
                // Validate an existing destination through the same handle checks as Load.
                // A new snapshot must not replace a file that appeared after this check.
                var replace = openRead is null || Path.Exists(_path);
                if (replace && openRead is not null) openRead(_path).Dispose();
                File.Move(temporary, _path, overwrite: replace);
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

    private bool IsRegularTarget()
    {
        var directory = Path.GetDirectoryName(_path)!;
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint) ||
            !OperatingSystem.IsWindows() && File.GetUnixFileMode(directory) != PrivateDirectory)
        {
            return false;
        }
        return !Path.Exists(_path) ||
            (File.GetAttributes(_path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0 &&
            (OperatingSystem.IsWindows() || File.GetUnixFileMode(_path) == PrivateFile);
    }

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
