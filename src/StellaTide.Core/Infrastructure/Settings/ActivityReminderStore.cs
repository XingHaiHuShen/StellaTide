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

    public IReadOnlyList<ActivityReminder> Load() => ReadSnapshot().Reminders;

    ReminderSnapshot IActivityReminderStore.ReadSnapshot() => ReadSnapshot();

    private ReminderSnapshot ReadSnapshot()
    {
        try
        {
            if (!IsRegularTarget(out var exists))
            {
                return new(ReminderReadStatus.Rejected, []);
            }
            if (!exists) return new(ReminderReadStatus.Missing, []);

            using var stream = openRead is null
                ? File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)
                : openRead(_path);
            if (stream.Length > MaximumBytes || JsonSerializer.Deserialize<ActivityReminder[]>(stream) is not { } entries)
                return new(ReminderReadStatus.Invalid, []);
            return new(ReminderReadStatus.Loaded, LatestResults(entries));
        }
        catch (JsonException)
        {
            return new(ReminderReadStatus.Invalid, []);
        }
        catch (IOException)
        {
            return new(ReminderReadStatus.Unavailable, []);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            return new(ReminderReadStatus.Rejected, []);
        }
    }

    public void Save(IReadOnlyList<ActivityReminder> reminders) => TrySave(reminders);

    bool IActivityReminderStore.TrySave(IReadOnlyList<ActivityReminder> reminders) => TrySave(reminders);

    private bool TrySave(IReadOnlyList<ActivityReminder> reminders)
    {
        ArgumentNullException.ThrowIfNull(reminders);
        try
        {
            var directory = Path.GetDirectoryName(_path)!;
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, PrivateDirectory);
            if (!IsRegularTarget(out var replace))
            {
                return false;
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(LatestResults(reminders));
            if (bytes.Length > MaximumBytes)
            {
                return false;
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
                if (replace && openRead is not null) openRead(_path).Dispose();
                File.Move(temporary, _path, overwrite: replace);
                return true;
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    private bool IsRegularTarget(out bool exists)
    {
        // Exists() also returns false for access errors. Only a missing path
        // permits starting a new snapshot without first loading its contents.
        exists = false;
        try
        {
            var directory = Path.GetDirectoryName(_path)!;
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint) ||
                !OperatingSystem.IsWindows() && File.GetUnixFileMode(directory) != PrivateDirectory)
            {
                return false;
            }
            var attributes = File.GetAttributes(_path);
            exists = true;
            return (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0 &&
                (OperatingSystem.IsWindows() || File.GetUnixFileMode(_path) == PrivateFile);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            exists = false;
            return true;
        }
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
