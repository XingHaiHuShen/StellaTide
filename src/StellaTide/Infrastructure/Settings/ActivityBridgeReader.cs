using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Settings;

// Each Obsidian vault atomically replaces one snapshot outside the vault.
// Files are inert data. No paths, commands or prompts from the sender are used.
internal sealed class ActivityBridgeReader(string? directory = null, TimeProvider? clock = null)
{
    private const int MaximumBytes = 64 * 1024;
    private const int MaximumFiles = 32;
    private const int LifetimeMilliseconds = 8000;
    private readonly string _directory = directory ?? Path.Combine(AppPaths.LocalDataDirectory, "bridge-v1");
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Cached> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _available = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileState> _files = [];
    private FileState[] _sources = [];
    private ActivityBridgeSnapshot _snapshot = ActivityBridgeSnapshot.Empty;
    private long _sampledAt;
    private long _expiresAt;

    private sealed record Cached(DateTime Modified, long Size, FileState State);
    private sealed record FileState(int Version, long UpdatedAt, string[]? Receipts, Wait[]? Waits);
    private sealed record Wait(string ThreadId, string TurnId, bool Approval, bool Question, long ApprovalEndedAt,
        JsonElement SideChat, JsonElement ActionRequired);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 5 };

    public ActivityBridgeSnapshot Read()
    {
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        FindSnapshots(now);
        // The monitor polls twice a second and uses reference identity to skip
        // reconciliation. Rebuild only on a different set/order of files, a
        // clock rollback or the first expiring wait or approval settlement.
        if (now >= _sampledAt && now < _expiresAt && _files.SequenceEqual(_sources))
            return _snapshot;

        _sources = _files.ToArray();
        _sampledAt = now;
        _expiresAt = long.MaxValue;
        return _snapshot = Merge(now);
    }

    private void FindSnapshots(long now)
    {
        _files.Clear();
        _available.Clear();
        var directory = new DirectoryInfo(_directory);
        try
        {
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                _cache.Clear();
                return;
            }
            foreach (var file in directory.EnumerateFiles("*.json").Take(MaximumFiles))
            {
                if (file.Name.Length != 21 || !file.Name[..16].All(char.IsAsciiHexDigitLower) ||
                    file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length is <= 0 or > MaximumBytes)
                {
                    continue;
                }
                _available.Add(file.Name);
                var state = Load(file);
                if (state is not { Version: 1, UpdatedAt: > 0, Receipts.Length: <= 256, Waits.Length: <= 64 } ||
                    state.UpdatedAt > now + 1000)
                {
                    continue;
                }
                _files.Add(state);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // An unavailable companion must not block normal activity monitoring.
        }
        foreach (var name in _cache.Keys)
        {
            if (!_available.Contains(name)) _cache.Remove(name);
        }
    }

    private ActivityBridgeSnapshot Merge(long now)
    {
        if (_sources.Length == 0) return ActivityBridgeSnapshot.Empty;
        var receipts = new HashSet<string>(StringComparer.Ordinal);
        var waits = new Dictionary<(string Session, string Turn), BridgeInteraction>();
        foreach (var state in _sources)
        {
            foreach (var hash in state.Receipts!)
            {
                if (hash is { Length: 64 } && hash.All(char.IsAsciiHexDigitLower))
                    receipts.Add(hash);
            }
            if (state.Waits!.Length == 0 || now - state.UpdatedAt >= LifetimeMilliseconds) continue;
            _expiresAt = Math.Min(_expiresAt, state.UpdatedAt + LifetimeMilliseconds);
            foreach (var entry in state.Waits)
            {
                if (entry is null || !IsIdentifier(entry.ThreadId) || !IsIdentifier(entry.TurnId)) continue;
                var key = (entry.ThreadId, entry.TurnId);
                var existing = waits.GetValueOrDefault(key);
                // Optional v1 flags are affirmative only on a literal true.
                // A fresh side sample replaces that fork's old prompt state.
                // Persistent waits retain their cross-vault union.
                var side = entry.SideChat.ValueKind == JsonValueKind.True;
                var action = side && entry.ActionRequired.ValueKind == JsonValueKind.True;
                var sample = side ? DateTimeOffset.FromUnixTimeMilliseconds(state.UpdatedAt).UtcTicks : 0;
                if (existing is { SideChat: true } && existing.SampleTicks > sample) continue;
                if (side && sample > existing?.SampleTicks) existing = null;
                long endedAt = 0;
                if (entry.ApprovalEndedAt > 0 && entry.ApprovalEndedAt <= state.UpdatedAt &&
                    (action || now - entry.ApprovalEndedAt < LifetimeMilliseconds))
                {
                    // Overlapping prompts can outlast the normal settlement
                    // window. A live sample attests to its own boundary only.
                    if (!action) _expiresAt = Math.Min(_expiresAt, entry.ApprovalEndedAt + LifetimeMilliseconds);
                    endedAt = DateTimeOffset.FromUnixTimeMilliseconds(entry.ApprovalEndedAt).UtcTicks;
                }
                waits[key] = new(entry.ThreadId, entry.TurnId, entry.Approval || existing?.Approval == true,
                    entry.Question || existing?.Question == true, Math.Max(endedAt, existing?.ApprovalSettledTicks ?? 0),
                    side, action || existing?.ActionRequired == true, sample);
            }
        }
        return receipts.Count == 0 && waits.Count == 0 ? ActivityBridgeSnapshot.Empty :
            new([.. waits.Values], (session, turn, result) => receipts.Count > 0 && result is
                CodexTurnStatus.Completed or CodexTurnStatus.Failed && receipts.Contains(Key(session, turn, result)));
    }

    private FileState? Load(FileInfo file)
    {
        if (_cache.TryGetValue(file.Name, out var cached) &&
            cached.Modified == file.LastWriteTimeUtc && cached.Size == file.Length)
        {
            return cached.State;
        }
        try
        {
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaximumBytes)
            {
                return null;
            }
            var state = JsonSerializer.Deserialize<FileState>(stream, JsonOptions);
            if (state is not null)
            {
                _cache[file.Name] = new(file.LastWriteTimeUtc, file.Length, state);
            }
            return state;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    private static bool IsIdentifier(string? id) =>
        id is { Length: 36 } && Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty;

    internal static string Key(string session, string turn, CodexTurnStatus result)
    {
        var outcome = result == CodexTurnStatus.Completed ? "completed" : "failed";
        var bytes = Encoding.UTF8.GetBytes($"{session}\n{turn}\n{outcome}");
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
