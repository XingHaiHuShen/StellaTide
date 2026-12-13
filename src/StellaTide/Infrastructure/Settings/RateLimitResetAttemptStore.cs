using System.IO;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using StellaTide.Application;
using StellaTide.Localization;

namespace StellaTide.Infrastructure.Settings;

public sealed class RateLimitResetAttemptStore
{
    private readonly object _sync = new();
    private readonly string _path;
    private readonly string? _legacyPath;
    private readonly TimeProvider _clock;
    private List<PersistedRateLimitResetAttempt>? _attempts;

    public RateLimitResetAttemptStore(string? path = null)
        : this(path ?? AppPaths.PendingRateLimitResetAttemptFile, path is null ? AppPaths.LegacyPendingResetFile : null)
    {
    }

    internal RateLimitResetAttemptStore(string path, string? legacyPath, TimeProvider? clock = null)
    {
        _path = Path.GetFullPath(path);
        _legacyPath = legacyPath is null ? null : Path.GetFullPath(legacyPath);
        _clock = clock ?? TimeProvider.System;
    }

    public string GetOrCreate(string? creditId) => GetOrCreate(creditId, default);

    internal string GetOrCreate(string? creditId, ResetContext context)
    {
        lock (_sync)
        {
            var attempts = GetAttempts();
            var now = _clock.GetUtcNow();
            if (context.AutomaticExpiry is { } deadline &&
                (string.IsNullOrWhiteSpace(creditId) || !IsFingerprint(context.AccountKey) ||
                 deadline <= now || deadline - now > TimeSpan.FromMinutes(1)))
            {
                throw new InvalidOperationException(Strings.Get("Usage_ResetNoCredit"));
            }
            var existing = attempts.FirstOrDefault(attempt =>
                string.Equals(attempt.CreditId, creditId, StringComparison.Ordinal));
            if (attempts.Exists(attempt => Conflicts(attempt, creditId, context, now)))
            {
                throw new InvalidOperationException(Strings.Get("Error_ResetPending"));
            }
            if (existing is not null)
            {
                return existing.IdempotencyKey;
            }

            CheckLegacyAttempt(creditId);
            var created = new PersistedRateLimitResetAttempt(
                creditId,
                Guid.NewGuid().ToString(),
                context.AutomaticExpiry.HasValue ? context.AccountKey : null,
                context.AutomaticExpiry);
            var updated = attempts.Append(created).ToList();
            Save(updated);
            _attempts = updated;
            return created.IdempotencyKey;
        }
    }

    private static bool IsFingerprint(string? key) => key is { Length: 64 } && key.All(char.IsAsciiHexDigitUpper);

    private static bool Conflicts(PersistedRateLimitResetAttempt pending, string? creditId,
        ResetContext context, DateTimeOffset now)
    {
        if (pending.AutomaticExpiry is not { } expiry)
        {
            // Keep the original manual retry behavior. An uncertain, unnumbered
            // request could have consumed any card, so never follow it automatically.
            return context.AutomaticExpiry.HasValue && pending.CreditId is null;
        }
        if (pending.AccountKey != context.AccountKey && context.AccountKey is not null)
        {
            return pending.CreditId == creditId;
        }
        if (creditId is null)
        {
            return expiry > now;
        }
        return context.AutomaticExpiry is { } next &&
            (creditId == pending.CreditId ? next != expiry : (next - expiry).Duration() < TimeSpan.FromMinutes(1));
    }

    public void Complete(string? creditId)
    {
        lock (_sync)
        {
            var attempts = GetAttempts();
            var updated = attempts.Where(attempt =>
                    !string.Equals(attempt.CreditId, creditId, StringComparison.Ordinal))
                .ToList();
            if (updated.Count != attempts.Count)
            {
                Save(updated);
                _attempts = updated;
            }
        }
    }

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
            if (content is null || !Parse(content).Exists(attempt =>
                creditId is null || attempt.CreditId is null ||
                string.Equals(attempt.CreditId, creditId, StringComparison.Ordinal)))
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

    private List<PersistedRateLimitResetAttempt> GetAttempts() =>
        _attempts ??= File.Exists(_path) ? Parse(File.ReadAllText(_path)) : [];

    private static List<PersistedRateLimitResetAttempt> Parse(string content)
    {
        try
        {
            var attempts = JsonSerializer.Deserialize<List<PersistedRateLimitResetAttempt>>(content) ??
                throw new InvalidDataException(
                    "The pending rate-limit reset attempt file is empty.");
            if (attempts.Any(attempt =>
                    attempt is null ||
                    (attempt.CreditId is not null && string.IsNullOrWhiteSpace(attempt.CreditId)) ||
                    string.IsNullOrWhiteSpace(attempt.IdempotencyKey) ||
                    (attempt.AutomaticExpiry is not null &&
                        (attempt.CreditId is null || !IsFingerprint(attempt.AccountKey)))) ||
                attempts.GroupBy(attempt => attempt.CreditId, StringComparer.Ordinal)
                    .Any(group => group.Count() > 1))
            {
                throw new InvalidDataException(
                    "The pending rate-limit reset attempt file is invalid.");
            }

            return attempts;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                "The pending rate-limit reset attempt file is invalid.",
                ex);
        }
    }

    private void Save(IReadOnlyList<PersistedRateLimitResetAttempt> attempts)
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
                JsonSerializer.Serialize(stream, attempts);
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

    private sealed record PersistedRateLimitResetAttempt(
        string? CreditId,
        string IdempotencyKey,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AccountKey = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? AutomaticExpiry = null);
}
