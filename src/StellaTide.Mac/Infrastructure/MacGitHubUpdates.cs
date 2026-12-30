using System.Net.Http.Headers;
using System.Text.Json;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Updates;

namespace StellaTide.Mac.Infrastructure;

internal sealed record MacUpdateQuery(UpdateRelease? Release, UpdateQuota? Quota);

internal sealed class MacGitHubUpdates : IDisposable
{
    private const string Repository = "XingHaiHuShen/StellaTide";
    private const string Releases = $"https://github.com/{Repository}/releases";
    private const string ListUrl = $"https://api.github.com/repos/{Repository}/releases";
    // GitHub can use the repository ID instead of owner/name in pagination links.
    private const string NumericListUrl = "https://api.github.com/repositories/1494087089/releases";
    private const string TagPrefix = "mac-v";
    private const int PageSize = 50;
    private const int MaximumPages = 10;
    private const int MaximumPageBytes = 2 * 1024 * 1024;
    private readonly HttpClient _client;
    private readonly Action<string, string, CancellationToken>? _commit;

    internal MacGitHubUpdates() : this(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false },
        AppKit.DownloadDestination.Commit)
    {
    }

    internal MacGitHubUpdates(HttpMessageHandler handler, Action<string, string, CancellationToken>? commit = null)
    {
        _commit = commit;
        _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("StellaTide");
    }

    internal async Task<UpdateRelease?> CheckAsync(CancellationToken cancellationToken) =>
        (await QueryAsync(null, cancellationToken).ConfigureAwait(false)).Release;

    internal async Task<MacUpdateQuery> QueryAsync(string? token, CancellationToken cancellationToken)
    {
        // /releases/latest belongs to Windows. The releases list has no tag filter
        // or guaranteed version order, so never claim success with a partial scan.
        cancellationToken.ThrowIfCancellationRequested();
        var authorization = token is null ? null : GitHubReleaseAccess.PersonalAuthorization(token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            Version? latest = null;
            var duplicateLatest = false;
            JsonElement selected = default;
            var buffer = new byte[MaximumPageBytes + 1];
            for (var page = 1; page <= MaximumPages; page++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{ListUrl}?per_page={PageSize}&page={page}");
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
                request.Headers.Authorization = authorization;
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                // Each page must prove personal access, including pages without a Mac release.
                var quota = GitHubReleaseAccess.ValidateResponse(response, authorization is not null, MaximumPageBytes);
                using var json = await ReadPageAsync(response, buffer, timeout.Token).ConfigureAwait(false);
                foreach (var item in json.RootElement.EnumerateArray())
                {
                    if (ReleaseVersion(item) is not { } version) continue;
                    if (latest is null || version > latest)
                    {
                        latest = version;
                        duplicateLatest = false;
                        selected = item.Clone();
                    }
                    else if (version == latest)
                    {
                        duplicateLatest = true;
                    }
                }
                timeout.Token.ThrowIfCancellationRequested();
                if (!HasNextPage(response.Headers, page + 1))
                {
                    // Only the final highest version must be unique and still have its asset.
                    if (duplicateLatest) throw new InvalidDataException("Ambiguous Mac release.");
                    return new MacUpdateQuery(latest is null ? null : ParseRelease(selected, latest), quota);
                }
            }
            throw new InvalidDataException("Too many GitHub release pages.");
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

    private static async Task<JsonDocument> ReadPageAsync(HttpResponseMessage response, byte[] buffer, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token)
            .ConfigureAwait(false);
        if (length > MaximumPageBytes || response.Content.Headers.ContentLength is { } size && length != size)
            throw new InvalidDataException("Invalid GitHub release page size.");
        var document = JsonDocument.Parse(buffer.AsMemory(0, length),
            new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 24 });
        if (document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() <= PageSize)
            return document;
        document.Dispose();
        throw new InvalidDataException("Expected a GitHub release list.");
    }

    private static bool HasNextPage(HttpResponseHeaders headers, int page)
    {
        if (!headers.TryGetValues("Link", out var links)) return false;
        var next = false;
        foreach (var link in links.SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries)))
        {
            var parts = link.Split(';', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !parts[0].StartsWith('<') || !parts[0].EndsWith('>'))
                throw new InvalidDataException("Malformed GitHub pagination.");
            if (parts[1] is "rel=\"prev\"" or "rel=\"first\"" or "rel=\"last\"") continue;

            // Only accept the next consecutive page. Rebuild the request from
            // constants rather than passing a response-provided URL to HttpClient.
            var url = parts[0][1..^1].Split('?');
            if (next || parts[1] != "rel=\"next\"" || url.Length != 2 || url[0] is not (ListUrl or NumericListUrl) ||
                (url[1] != $"page={page}&per_page={PageSize}" && url[1] != $"per_page={PageSize}&page={page}"))
                throw new InvalidDataException("Untrusted GitHub release page.");
            next = true;
        }
        return next;
    }

    // The 0.6.2 transition client understands both channels. Stable clients
    // never offer a preview, even if it appears first in the release list.
    internal static bool IsStableVersion(Version version) => version is { Major: >= 2, Build: >= 0, Revision: -1 };

    private static Version? ReleaseVersion(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Invalid GitHub release.");
        if (GitHubReleaseMetadata.Text(item, "tag_name") is not { } tag ||
            !tag.StartsWith(TagPrefix, StringComparison.Ordinal) ||
            !Version.TryParse(tag.AsSpan(TagPrefix.Length), out var version) ||
            !IsStableVersion(version) || tag != $"{TagPrefix}{version}")
            return null;
        if (!item.TryGetProperty("draft", out var draft) ||
            !item.TryGetProperty("prerelease", out var preview) ||
            draft.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            preview.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Invalid Mac release status.");
        return !draft.GetBoolean() && !preview.GetBoolean() ? version : null;
    }

    internal const string Folder = "StellaTide-Mac";
    internal static string Package(Version version) => $"{Folder}-{version}-arm64.zip";
    private static string PackageUrl(Version version) => $"{Releases}/download/{TagPrefix}{version}/{Package(version)}";

    private static UpdateRelease ParseRelease(JsonElement item, Version version)
    {
        if (GitHubReleaseMetadata.Text(item, "html_url") != $"{Releases}/tag/{TagPrefix}{version}")
            throw new InvalidDataException("Invalid Mac release.");

        return GitHubReleaseMetadata.ParsePackage(item, version, Package(version), PackageUrl(version));
    }

    internal static void ValidateSource(UpdateRelease release)
    {
        if (!IsStableVersion(release.Version) ||
            release.DownloadUri.OriginalString != PackageUrl(release.Version))
            throw new InvalidDataException("The update does not belong to this Mac release channel.");
    }

    internal Task DownloadAsync(UpdateRelease release, string destination, IProgress<long>? progress,
        CancellationToken cancellationToken, Action<long>? onRetry = null)
    {
        ValidateSource(release);
        return UpdatePackageDownloader.DownloadAsync(_client, release, destination, progress,
            GitHubReleaseMetadata.IsAssetRedirect, cancellationToken, _commit, retryOnce: true, onRetry: onRetry);
    }

    public void Dispose() => _client.Dispose();
}
