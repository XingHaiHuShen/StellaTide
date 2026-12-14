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

    internal IReadOnlyList<ResetWindow> RestoreWindows()
    {
        lock (_sync)
        {
            try
            {
                var now = _clock.GetUtcNow();
                return GetAttempts()
                    .Where(entry => entry.Redeemed || now - entry.WindowExpiry < ResetContext.LeadTime)
                    .Select(entry => new ResetWindow(entry.AccountKey!, entry.WindowExpiry,
                        entry.Redeemed ? null : entry.CreditId, entry.Redeemed ? entry.ManualAt : null)).ToArray();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException)
            {
                // A damaged file must not prevent startup. GetOrCreate still
                // requires a valid, writable store before any RPC can be sent.
                return [];
            }
        }
    }

    internal string GetOrCreate(string? creditId, ResetContext context) => GetOrCreate(creditId, context, out _);

    internal string GetOrCreate(string? creditId, ResetContext context, out bool created)
    {
        lock (_sync)
        {
            var attempts = GetAttempts();
            var now = _clock.GetUtcNow();
            if ((context.AccountKey is not null || context.ManualAt.HasValue || context.AutomaticExpiry.HasValue) &&
                !IsFingerprint(context.AccountKey))
            {
                throw new ResetAccountChangedException();
            }
            if (context.AutomaticExpiry is { } deadline &&
                (string.IsNullOrWhiteSpace(creditId) || deadline <= now || deadline - now > ResetContext.LeadTime))
            {
                throw new InvalidOperationException(Strings.Get("Usage_ResetNoCredit"));
            }
            var existing = attempts.FirstOrDefault(attempt => !attempt.Redeemed && attempt.CreditId == creditId);
            created = existing is null;
            if (attempts.Exists(attempt => Conflicts(attempt, creditId, context, now)))
            {
                throw new InvalidOperationException(Strings.Get("Error_ResetPending"));
            }
            if (created)
            {
                CheckLegacyAttempt(creditId);
            }
            // A retry may switch between manual and automatic. Add the
            // relevant window before sending, without changing the key.
            var pending = new PersistedRateLimitResetAttempt(
                creditId,
                existing?.IdempotencyKey ?? Guid.NewGuid().ToString(),
                existing?.AccountKey ?? context.AccountKey,
                existing?.AutomaticExpiry ?? context.AutomaticExpiry,
                ManualAt: existing?.ManualAt,
                ManualWindowExpiry: existing?.ManualWindowExpiry)
                .WithManualWindow(context, context.ManualAt);
            if (pending != existing)
            {
                Commit([.. attempts.Where(item => item != existing), pending]);
            }
            return pending.IdempotencyKey;
        }
    }

    private static bool IsFingerprint(string? key) => key is { Length: 64 } && key.All(char.IsAsciiHexDigitUpper);

    private static bool Conflicts(PersistedRateLimitResetAttempt pending, string? creditId,
        ResetContext context, DateTimeOffset now)
    {
        if (pending.AccountKey is not null && context.AccountKey is not null &&
            pending.AccountKey != context.AccountKey)
        {
            // Never reuse another account's key, including a count-only request.
            return !pending.Redeemed && pending.CreditId == creditId;
        }
        if (context.AutomaticExpiry is { } due && (pending.Redeemed || pending.CreditId != creditId))
        {
            // Until a definitive response, a named manual request may also
            // have succeeded. Keep the same key eligible, never its neighbor.
            if (pending.WindowExpiry is { } previous && ResetContext.Overlaps(previous, due, context.GrantedAt) ||
                pending.ManualAt is { } at && due > at && due - at <= ResetContext.LeadTime &&
                    (context.GrantedAt is null || context.GrantedAt <= at))
            {
                return true;
            }
        }
        if (pending.Redeemed)
        {
            return creditId is not null && pending.CreditId == creditId;
        }
        if (pending.AutomaticExpiry is not { } expiry)
        {
            // Keep the original manual retry behavior. An uncertain, unnumbered
            // request could have consumed any card, so never follow it automatically.
            return context.AutomaticExpiry.HasValue && pending.CreditId is null;
        }
        if (creditId is null)
        {
            return expiry > now;
        }
        return creditId == pending.CreditId && context.AutomaticExpiry is { } next && next != expiry;
    }

    public void Complete(string? creditId) => Complete(creditId, default, RateLimitResetOutcome.NoCredit);

    internal void Complete(string? creditId, ResetContext context, RateLimitResetOutcome outcome)
    {
        lock (_sync)
        {
            var attempts = GetAttempts();
            var pending = attempts.FirstOrDefault(attempt => !attempt.Redeemed && attempt.CreditId == creditId);
            if (pending is null)
            {
                return;
            }
            var updated = attempts.Where(attempt => attempt != pending).ToList();
            if (outcome is RateLimitResetOutcome.Reset or RateLimitResetOutcome.AlreadyRedeemed &&
                (pending.AutomaticExpiry.HasValue || pending.ManualAt.HasValue))
            {
                // Replace the uncertain attempt with its short-lived guard in one write.
                updated.Add(pending.WithManualWindow(context, _clock.GetUtcNow()) with { Redeemed = true });
            }
            Commit(updated);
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

    private List<PersistedRateLimitResetAttempt> GetAttempts()
    {
        if (_attempts is null)
        {
            try
            {
                _attempts = Parse(File.ReadAllText(_path));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                _attempts = [];
            }
        }
        var now = _clock.GetUtcNow();
        var retained = _attempts.Where(entry => !entry.Redeemed ||
            now - (entry.WindowExpiry ?? entry.ManualAt) < ResetContext.LeadTime).ToList();
        if (retained.Count != _attempts.Count)
        {
            Commit(retained);
        }
        return _attempts;
    }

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
                    (attempt.AccountKey is not null && !IsFingerprint(attempt.AccountKey)) ||
                    (attempt.Redeemed && (attempt.AccountKey is null ||
                        (attempt.AutomaticExpiry is null && attempt.ManualAt is null))) ||
                    (attempt.ManualAt.HasValue && attempt.AccountKey is null) ||
                    (attempt.ManualWindowExpiry is { } end && (attempt.ManualAt is not { } at ||
                        end <= at || end - at > ResetContext.LeadTime)) ||
                    (attempt.AutomaticExpiry is not null &&
                        (attempt.CreditId is null || !IsFingerprint(attempt.AccountKey)))) ||
                attempts.Where(attempt => !attempt.Redeemed).GroupBy(attempt => attempt.CreditId, StringComparer.Ordinal)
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

    private void Commit(List<PersistedRateLimitResetAttempt> attempts)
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
            _attempts = attempts;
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
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? AutomaticExpiry = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Redeemed = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ManualAt = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ManualWindowExpiry = null)
    {
        internal DateTimeOffset? WindowExpiry => AutomaticExpiry > ManualWindowExpiry
            ? AutomaticExpiry : ManualWindowExpiry ?? AutomaticExpiry;

        internal PersistedRateLimitResetAttempt WithManualWindow(ResetContext context, DateTimeOffset? at)
        {
            if (context.ManualAt is null || at is null) return this;
            var end = context.ManualWindowAt(at.Value);
            if (ManualWindowExpiry is { } prior && !(end > prior) && at - prior < ResetContext.LeadTime)
            {
                return this;
            }
            return this with { ManualAt = at, ManualWindowExpiry = end };
        }
    }
}
