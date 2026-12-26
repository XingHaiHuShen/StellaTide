using System.IO;
using System.Security;
using System.Text;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;

namespace StellaTide.Infrastructure.Settings;

public sealed class RateLimitResetAttemptStore
{
    private readonly string _path;
    private readonly string? _legacyPath;
    internal ResetAttemptJournal Journal { get; }

    public RateLimitResetAttemptStore(string? path = null)
        : this(path ?? AppPaths.PendingRateLimitResetAttemptFile, path is null ? AppPaths.LegacyPendingResetFile : null)
    {
    }

    internal RateLimitResetAttemptStore(string path, string? legacyPath, TimeProvider? clock = null)
    {
        _path = Path.GetFullPath(path);
        _legacyPath = legacyPath is null ? null : Path.GetFullPath(legacyPath);
        Journal = new ResetAttemptJournal(Read, Write, clock, CheckLegacyAttempt, strict: false)
        {
            NoCreditMessage = () => Strings.Get("Usage_ResetNoCredit"),
            PendingMessage = () => Strings.Get("Error_ResetPending")
        };
    }

    public string GetOrCreate(string? creditId) => GetOrCreate(creditId, default);

    internal IReadOnlyList<ResetWindow> RestoreWindows(UsageRateLimits? reading = null) => Journal.RestoreWindows(reading);

    internal string GetOrCreate(string? creditId, ResetContext context) => GetOrCreate(creditId, context, out _);

    internal string GetOrCreate(string? creditId, ResetContext context, out bool created) =>
        Journal.GetOrCreate(creditId, context, out created);

    public void Complete(string? creditId) => Complete(creditId, default, RateLimitResetOutcome.NoCredit);

    internal void Complete(string? creditId, ResetContext context, RateLimitResetOutcome outcome) =>
        Journal.Complete(creditId, context, outcome);

    private void CheckLegacyAttempt(string? creditId)
    {
        if (_legacyPath is null)
        {
            return;
        }

        // A reset without a credit ID can overlap any pending credit. Recheck
        // before issuing a new key so completion in the old app takes effect immediately.
        try
        {
            var content = LegacyWidgetFiles.ReadIfPresent(_legacyPath, 64 * 1024);
            if (content is null || !ResetAttemptJournal.ConflictsWithLegacy(content, creditId))
            {
                return;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new InvalidOperationException(Strings.Get("Error_LegacyResetPending"), ex);
        }

        throw new InvalidOperationException(Strings.Get("Error_LegacyResetPending"));
    }

    private string? Read()
    {
        try
        {
            return File.ReadAllText(_path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private void Write(string content)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(content));
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(_path))
            {
                File.Replace(temporaryPath, _path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temporaryPath, _path);
            }
        }
        finally
        {
            TryDeleteTemporaryFile(temporaryPath);
        }
    }

    private static void TryDeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
