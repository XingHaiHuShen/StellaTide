using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Settings;

// A hover can ask a running vault for the title of a known Claudian thread.
// The persisted bridge snapshots supply only the vault names, never titles.
internal sealed class BridgeSessionMetadataReader(ICodexSessionMetadataReader codex, string? directory = null)
    : ICodexSessionMetadataReader
{
    private readonly string _directory = directory ?? Path.Combine(AppPaths.LocalDataDirectory, "bridge-v1");

    public async Task<IReadOnlyDictionary<string, CodexSessionMetadata>> ReadAsync(
        IReadOnlyList<string> sessionIds, CancellationToken cancellationToken)
    {
        var original = await codex.ReadAsync(sessionIds, cancellationToken).ConfigureAwait(false);
        var targets = original.Where(pair => pair.Value.Source == "Claudian" && sessionIds.Contains(pair.Key))
            .Select(pair => pair.Key).ToArray();
        return await ReadVaultsAsync(original, targets, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyDictionary<string, CodexSessionMetadata>> ReadSideChatsAsync(
        IReadOnlyList<string> sessionIds, CancellationToken cancellationToken)
    {
        // Only a live Bridge observation identifies an ephemeral side chat.
        // Its own thread key resolves the parent label without consulting Codex.
        var targets = sessionIds.Distinct(StringComparer.Ordinal).ToArray();
        var fallback = targets.ToDictionary(id => id, _ => new CodexSessionMetadata(null, "Claudian"),
            StringComparer.Ordinal);
        return ReadVaultsAsync(fallback, targets, cancellationToken);
    }

    private async Task<IReadOnlyDictionary<string, CodexSessionMetadata>> ReadVaultsAsync(
        IReadOnlyDictionary<string, CodexSessionMetadata> original, string[] targets,
        CancellationToken cancellationToken)
    {
        if (targets.Length == 0)
        {
            return original;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var vaults = FindVaults();
        if (vaults.Length == 0)
        {
            return original;
        }

        var result = new Dictionary<string, CodexSessionMetadata>(original, StringComparer.Ordinal);
        foreach (var ids in targets.Chunk(100))
        {
            var nonce = Guid.NewGuid().ToString("N");
            var threads = ids.ToDictionary(id => Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes(nonce + "\n" + id))), StringComparer.Ordinal);
            var request = JsonSerializer.SerializeToUtf8Bytes(new { nonce, keys = threads.Keys });
            var answers = await Task.WhenAll(vaults.Select(vault =>
                QueryAsync(vault, request, cancellationToken))).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var group in answers.SelectMany(rows => rows).GroupBy(row => row.Key, StringComparer.Ordinal))
            {
                if (threads.TryGetValue(group.Key, out var id) && group.First().Title is { Length: > 0 } title &&
                    group.All(row => row.Title == title))
                {
                    result[id] = original[id] with { Title = title };
                }
            }
        }
        return result;
    }

    private string[] FindVaults()
    {
        try
        {
            var folder = new DirectoryInfo(_directory);
            if (folder.Exists && !folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return folder.EnumerateFiles("*.json").Take(32)
                    .Where(file => file.Name.Length == 21 && file.Name[..16].All(char.IsAsciiHexDigitLower) &&
                        !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    .Select(file => file.Name[..16]).ToArray();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
        return [];
    }

    private static async Task<List<(string Key, string? Title)>> QueryAsync(
        string vault, byte[] request, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(500));
            var token = timeout.Token;
            using var pipe = new NamedPipeClientStream(".", "StellaTide.Titles.v1." + vault, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Anonymous);
            // Closed vaults leave their receipts on disk. Never wait for them to open.
            await pipe.ConnectAsync(0, token).ConfigureAwait(false);
            var prefix = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(prefix, request.Length);
            await pipe.WriteAsync(prefix, token).ConfigureAwait(false);
            await pipe.WriteAsync(request, token).ConfigureAwait(false);
            await pipe.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
            var size = BinaryPrimitives.ReadInt32LittleEndian(prefix);
            if (size is <= 0 or > 65536)
            {
                return [];
            }

            var payload = new byte[size];
            await pipe.ReadExactlyAsync(payload, token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 3 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > 100)
            {
                return [];
            }
            var rows = new List<(string Key, string? Title)>();
            foreach (var row in root.EnumerateArray())
            {
                if (row.ValueKind == JsonValueKind.Array && row.GetArrayLength() == 2 &&
                    row[0].ValueKind == JsonValueKind.String && row[0].GetString() is { Length: 64 } key)
                {
                    var title = row[1].ValueKind == JsonValueKind.String ? row[1].GetString()?.Trim() : null;
                    rows.Add((key, title is { Length: > 0 and <= 256 } && !title.Any(char.IsControl) ? title : null));
                }
            }
            return rows;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or
            TimeoutException or JsonException or InvalidOperationException)
        {
            return [];
        }
    }
}
