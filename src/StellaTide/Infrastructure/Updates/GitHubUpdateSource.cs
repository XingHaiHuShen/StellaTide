using System.Globalization;
using System.IO;
using System.Net;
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
    private const int AnonymousLimit = 60;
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

    public Task<UpdateRelease> GetPersonalLatestAsync(string token, CancellationToken cancellationToken)
    {
        static bool HasPrefixAndValue(string value, string prefix) =>
            value.Length > prefix.Length && value.StartsWith(prefix, StringComparison.Ordinal);

        // Avoid sending an unrelated credential if someone pastes the wrong value.
        if (token is null || token.Length > 4096 ||
            (!HasPrefixAndValue(token, "github_pat_") && !HasPrefixAndValue(token, "ghp_")) ||
            token.Any(c => c != '_' && !char.IsAsciiLetterOrDigit(c)))
        {
            throw new UpdateQueryException(UpdateQueryFailure.InvalidToken);
        }
        return QueryAsync(token, cancellationToken);
    }

    private async Task<UpdateRelease> QueryAsync(string? token, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Latest);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
            if (token is not null)
            {
                // The same client also downloads public packages. Never set a default credential.
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new UpdateQueryException(token is null ? UpdateQueryFailure.Denied : UpdateQueryFailure.InvalidToken);
            }
            var remaining = HeaderNumber(response.Headers, "X-RateLimit-Remaining");
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                throw AccessFailure(response, remaining == 0);
            }
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentLength > MaximumMetadataBytes)
            {
                throw new InvalidDataException("Invalid GitHub release response.");
            }

            // A proxy can strip Authorization and still get a public release with HTTP 200.
            var limit = HeaderNumber(response.Headers, "X-RateLimit-Limit");
            if (token is not null && limit is not (> AnonymousLimit and <= int.MaxValue))
            {
                throw new UpdateQueryException(UpdateQueryFailure.Unverified);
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
            return ParseRelease(json.RootElement) with
            {
                Quota = limit is > 0 and <= int.MaxValue && remaining is >= 0 && remaining <= limit
                    ? new UpdateQuota((int)remaining.Value, (int)limit.Value) : null
            };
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

    private static long? HeaderNumber(HttpResponseHeaders headers, string name) =>
        headers.NonValidated.TryGetValues(name, out var values) && values.Count == 1 &&
        long.TryParse(values.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static UpdateQueryException AccessFailure(HttpResponseMessage response, bool exhausted)
    {
        var retry = response.Headers.RetryAfter;
        if (!exhausted && retry is null && response.StatusCode == HttpStatusCode.Forbidden)
        {
            return new UpdateQueryException(UpdateQueryFailure.Denied);
        }

        var now = DateTimeOffset.UtcNow;
        var retryAt = retry?.Delta is { } delay ? now + delay : retry?.Date;
        // GitHub also sends the hourly reset on secondary limits, where only Retry-After applies.
        if (exhausted && HeaderNumber(response.Headers, "X-RateLimit-Reset") is { } seconds &&
            seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            var reset = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (retryAt is null || reset > retryAt) retryAt = reset;
        }
        return new UpdateQueryException(UpdateQueryFailure.RateLimited, retryAt > now ? retryAt : null);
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
