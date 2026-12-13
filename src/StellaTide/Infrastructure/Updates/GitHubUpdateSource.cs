using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using StellaTide.Application.Updates;

namespace StellaTide.Infrastructure.Updates;

internal sealed class GitHubUpdateSource : IUpdateSource, IDisposable
{
    private const string Repository = "XingHaiHuShen/StellaTide";
    private const string Releases = $"https://github.com/{Repository}/releases";
    private const string Package = "StellaTide-win-x64.zip";
    private const int MaximumMetadataBytes = 256 * 1024;
    private static readonly Uri Latest = new($"https://api.github.com/repos/{Repository}/releases/latest");
    private readonly HttpClient _client;

    internal GitHubUpdateSource() : this(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    })
    {
    }

    internal GitHubUpdateSource(HttpMessageHandler handler)
    {
        _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("StellaTide");
    }

    public string Name => "GitHub";

    public async Task<UpdateRelease> GetLatestAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Latest);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentLength > MaximumMetadataBytes)
            {
                throw new InvalidDataException("Invalid GitHub release response.");
            }

            // A chunked response may omit Content-Length.
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bytes = new byte[MaximumMetadataBytes + 1];
            var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, timeout.Token)
                .ConfigureAwait(false);
            if (length > MaximumMetadataBytes)
            {
                throw new InvalidDataException("GitHub release response is too large.");
            }

            using var json = JsonDocument.Parse(bytes.AsMemory(0, length),
                new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 24 });
            return ParseRelease(json.RootElement);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Invalid GitHub release data.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("GitHub release check timed out.");
        }
        catch (HttpRequestException ex)
        {
            throw new HttpRequestException("GitHub release check failed.", null, ex.StatusCode);
        }
        catch (IOException)
        {
            throw new HttpRequestException("GitHub release response ended unexpectedly.");
        }
    }

    public async Task<IDownloadedUpdate> DownloadAsync(
        UpdateRelease release, IProgress<long> bytesReceived, CancellationToken cancellationToken)
    {
        var target = Path.Combine(Path.GetTempPath(), $"StellaTide-{Guid.NewGuid():N}.zip");
        await DownloadAsync(release, target, bytesReceived, cancellationToken).ConfigureAwait(false);
        return new DownloadedUpdate(target);
    }

    internal Task DownloadAsync(
        UpdateRelease release, string destinationPath, IProgress<long>? bytesReceived, CancellationToken cancellationToken)
    {
        if (release.DownloadUri.OriginalString != PackageUrl(release.Version))
        {
            throw new InvalidDataException("The update does not belong to this GitHub release.");
        }

        return UpdatePackageDownloader.DownloadAsync(_client, release, destinationPath, bytesReceived,
            static uri => uri.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com" &&
                uri.AbsolutePath.StartsWith("/github-production-release-asset/", StringComparison.Ordinal),
            cancellationToken);
    }

    private static string PackageUrl(Version version) => $"{Releases}/download/v{version}/{Package}";

    private static UpdateRelease ParseRelease(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("prerelease", out var preview) || preview.ValueKind != JsonValueKind.False ||
            Text(root, "tag_name") is not { Length: > 1 } tag || tag[0] != 'v' ||
            !Version.TryParse(tag.AsSpan(1), out var version) || version.Build < 0 || version.Revision >= 0 ||
            tag != $"v{version}" || Text(root, "html_url") != $"{Releases}/tag/{tag}" ||
            !root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Expected a stable StellaTide release.");
        }

        UpdateRelease? release = null;
        var url = PackageUrl(version);
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object || Text(asset, "name") != Package)
            {
                continue;
            }
            if (release is not null || Text(asset, "state") != "uploaded" ||
                Text(asset, "browser_download_url") != url ||
                !asset.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt64(out var length) || length is <= 0 or > UpdatePackageDownloader.MaximumPackageBytes ||
                Text(asset, "digest") is not { Length: 71 } digest ||
                !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(char.IsAsciiHexDigit))
            {
                throw new InvalidDataException("Invalid GitHub package metadata.");
            }

            release = new UpdateRelease(version, ReleaseNotes(Text(root, "body")), length, digest[7..].ToLowerInvariant(),
                new Uri(url));
        }

        return release ?? throw new InvalidDataException("Missing Windows x64 package.");
    }

    private static string? Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string ReleaseNotes(string? body)
    {
        // Our workflow puts download and installation instructions above GitHub's generated changes.
        const string heading = "## What's Changed";
        var lines = (body ?? string.Empty).ReplaceLineEndings("\n").Split('\n');
        var start = Array.IndexOf(lines, heading);
        if (start < 0)
        {
            return body?.Trim() ?? string.Empty;
        }

        var notes = new List<string>();
        foreach (var line in lines.Skip(start + 1))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal) ||
                line.StartsWith("**Full Changelog**", StringComparison.Ordinal))
            {
                break;
            }
            var author = line.LastIndexOf(" by @", StringComparison.Ordinal);
            var text = author > 0 && line.Contains($" in https://github.com/{Repository}/pull/", StringComparison.Ordinal)
                ? line[..author] : line;
            notes.Add(text.StartsWith("* ", StringComparison.Ordinal) ? "• " + text[2..] : text);
        }
        return string.Join(Environment.NewLine, notes).Trim();
    }

    public void Dispose() => _client.Dispose();
}
