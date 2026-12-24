using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using StellaTide.Application.Updates;

namespace StellaTide.Infrastructure.Updates;

internal sealed class GitHubUpdateSource : IPersonalUpdateSource, IDisposable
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

    public Task<UpdateRelease> GetLatestAsync(CancellationToken cancellationToken) =>
        QueryAsync(null, cancellationToken);

    public Task<UpdateRelease> GetPersonalLatestAsync(string token, CancellationToken cancellationToken) =>
        QueryAsync(GitHubReleaseAccess.PersonalAuthorization(token), cancellationToken);

    private async Task<UpdateRelease> QueryAsync(AuthenticationHeaderValue? authorization, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Latest);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
            request.Headers.Authorization = authorization;
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            var quota = GitHubReleaseAccess.ValidateResponse(response, authorization is not null, MaximumMetadataBytes);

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
            return ParseRelease(json.RootElement) with { Quota = quota };
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Invalid GitHub release data.");
        }
        catch (OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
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

            var notes = GitHubReleaseNotes.Parse(Text(root, "body") ?? string.Empty);
            release = new UpdateRelease(version, notes.English, length, digest[7..].ToLowerInvariant(), new Uri(url))
            {
                ChineseNotes = notes.Chinese
            };
        }

        return release ?? throw new InvalidDataException("Missing Windows x64 package.");
    }

    private static string? Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public void Dispose() => _client.Dispose();
}
