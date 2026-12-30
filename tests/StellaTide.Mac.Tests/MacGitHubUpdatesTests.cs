using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using StellaTide.Application.Updates;
using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac.Tests;

public sealed class MacGitHubUpdatesTests : IDisposable
{
    private const string Api = "https://api.github.com/repos/XingHaiHuShen/StellaTide/releases";
    private const string Releases = "https://github.com/XingHaiHuShen/StellaTide/releases";
    private const string First = $"{Api}?per_page=50&page=1";
    private const string Second = $"{Api}?per_page=50&page=2";
    private const string TestToken = "github_pat_example";
    private const string Download = $"{Releases}/download/mac-v2.1.2/StellaTide-Mac-2.1.2-arm64.zip";
    private static readonly byte[] Payload = new byte[123_456];
    private static readonly string Hash = Convert.ToHexStringLower(SHA256.HashData(Payload));
    private static readonly UpdateRelease Package = new(new Version(2, 1, 2), "", Payload.Length, Hash, new Uri(Download));
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("StellaTide.Tests.MacUpdate.");
    private string Target => Path.Combine(_folder.FullName, "download.zip");

    public void Dispose()
    {
        File.Delete(Target);
        _folder.Delete();
    }

    [Fact]
    public async Task ScansAllPagesAndSelectsByNumericVersionWithBothLanguages()
    {
        var old = Release("2.9.9");
        old["assets"] = new JsonArray();
        var current = Release("2.10.1");
        current["assets"]!.AsArray().Insert(0, new JsonObject { ["name"] = "StellaTide-win-x64.zip" });
        var requests = 0;
        using var source = Source(request =>
        {
            Assert.Equal("application/vnd.github+json", Assert.Single(request.Headers.Accept).MediaType);
            Assert.Equal("2026-03-10", Assert.Single(request.Headers.GetValues("X-GitHub-Api-Version")));
            Assert.Equal($"{Api}?per_page=50&page={++requests}", request.RequestUri!.OriginalString);
            return requests switch
            {
                1 => WithLinks(List(old),
                    $"<{Api}?per_page=50&page=2>; rel=\"next\", <{Api}?page=3&per_page=50>; rel=\"last\""),
                2 => WithLinks(List(current),
                    "<https://api.github.com/repositories/1494087089/releases?page=3&per_page=50>; rel=\"next\""),
                3 => WithLinks(List(Release("2.10.0")), $"<{Api}?per_page=50&page=2>; rel=\"prev\""),
                _ => throw new InvalidOperationException()
            };
        });

        var latest = Assert.IsType<UpdateRelease>(await source.CheckAsync(CancellationToken.None));
        Assert.Equal(3, requests);
        Assert.Equal(new Version(2, 10, 1), latest.Version);
        Assert.Equal("• Updated", latest.EnglishNotes);
        Assert.Equal("• 更新", latest.ChineseNotes);
        Assert.Equal(Payload.Length, latest.Size);
        Assert.Equal(Hash, latest.Sha256);
        Assert.Equal($"{Releases}/download/mac-v2.10.1/StellaTide-Mac-2.10.1-arm64.zip",
            latest.DownloadUri.OriginalString);
    }

    [Fact]
    public async Task StableClientsIgnoreTheMigrationPreviewEvenWithoutOtherReleases()
    {
        using var source = Source(_ => List(Preview("0.6.2"), Preview("0.6.1")));
        Assert.Null(await source.CheckAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SelectsTheFirstStableMacReleaseOverTheMigrationPreviewAndWindows()
    {
        const string stable = $"{Releases}/download/mac-v2.0.0/StellaTide-Mac-2.0.0-arm64.zip";
        var windows = new JsonObject { ["tag_name"] = "v2.0.0", ["draft"] = false, ["prerelease"] = false };
        using var source = Source(request => request.RequestUri!.OriginalString switch
        {
            First => WithLinks(List(Preview("0.6.2"), windows), $"<{Second}>; rel=\"next\""),
            Second => List(Release("2.0.0"), Preview("0.6.1")),
            stable => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) },
            _ => throw new InvalidOperationException("Unexpected network request.")
        });
        var release = Assert.IsType<UpdateRelease>(await source.CheckAsync(CancellationToken.None));
        Assert.Equal(new Version(2, 0, 0), release.Version);
        Assert.Equal(stable, release.DownloadUri.OriginalString);
        await source.DownloadAsync(release, Target, null, CancellationToken.None);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target));
    }

    [Fact]
    public async Task LaterStableMajorsRemainEligible()
    {
        using var source = Source(_ => List(Release("2.20.9"), Release("3.0.0"), Preview("3.1.0")));
        var release = Assert.IsType<UpdateRelease>(await source.CheckAsync(CancellationToken.None));
        Assert.Equal(new Version(3, 0, 0), release.Version);
        MacGitHubUpdates.ValidateSource(release);
    }

    [Fact]
    public async Task PersonalAccessIsLimitedToRebuiltMetadataPagesAndUsesTheFinalQuota()
    {
        const string cdn = "https://release-assets.githubusercontent.com/github-production-release-asset/1/2?sig=test";
        var calls = 0;
        using var source = Source(request =>
        {
            var url = request.RequestUri!.OriginalString;
            if (++calls <= 2)
            {
                Assert.Equal(calls == 1 ? First : Second, url);
                Assert.Equal($"Bearer {TestToken}", request.Headers.Authorization?.ToString());
                return calls == 1
                    ? WithLinks(Personal(List(Release()), "4999"),
                        "<https://api.github.com/repositories/1494087089/releases?page=2&per_page=50>; rel=\"next\"")
                    : Personal(List(), "4998");
            }
            Assert.False(request.Headers.Contains("Authorization"));
            return (calls, url) switch
            {
                (3, Download) or (5, Download) => Redirect(cdn),
                (4, cdn) => new(HttpStatusCode.ServiceUnavailable),
                (6, cdn) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) },
                (7, First) => List(),
                _ => throw new InvalidOperationException("Unexpected network request.")
            };
        }, allowPersonal: true);

        var result = await source.QueryAsync(TestToken, CancellationToken.None);
        var release = Assert.IsType<UpdateRelease>(result.Release);
        Assert.Equal(Download, release.DownloadUri.OriginalString);
        Assert.Equal(new UpdateQuota(4998, 5000), result.Quota);
        Assert.DoesNotContain(TestToken, result.ToString(), StringComparison.Ordinal);
        await source.DownloadAsync(release, Target, null, CancellationToken.None);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target));
        Assert.Null(await source.CheckAsync(CancellationToken.None));
        Assert.Equal(7, calls);
    }

    [Fact]
    public async Task PersonalQuotaDoesNotRequireAMacRelease()
    {
        using var source = Source(_ => Personal(List(), "0"), allowPersonal: true);
        var result = await source.QueryAsync(TestToken, CancellationToken.None);
        Assert.Null(result.Release);
        Assert.Equal(new UpdateQuota(0, 5000), result.Quota);
    }

    [Theory]
    [InlineData("")]
    [InlineData("github_pat_")]
    [InlineData("other_service")]
    [InlineData("ghp_example\r\nOther: header")]
    public async Task InvalidPersonalInputNeverBecomesAnAnonymousRequest(string token)
    {
        using var source = Source(_ => throw new InvalidOperationException("Unexpected network request."));
        var error = await Assert.ThrowsAsync<UpdateQueryException>(() => source.QueryAsync(token, CancellationToken.None));
        Assert.Equal(UpdateQueryFailure.InvalidToken, error.Failure);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, nameof(UpdateQueryFailure.Unverified))]
    [InlineData(HttpStatusCode.Unauthorized, nameof(UpdateQueryFailure.InvalidToken))]
    [InlineData(HttpStatusCode.Forbidden, nameof(UpdateQueryFailure.Denied))]
    [InlineData(HttpStatusCode.TooManyRequests, nameof(UpdateQueryFailure.RateLimited))]
    public async Task AFailedPersonalPageDiscardsEarlierResultsWithoutRetry(HttpStatusCode status, string failure)
    {
        var calls = 0;
        using var source = Source(request =>
        {
            Assert.Equal($"Bearer {TestToken}", request.Headers.Authorization?.ToString());
            Assert.Equal(++calls == 1 ? First : Second, request.RequestUri!.OriginalString);
            if (calls == 1) return WithLinks(Personal(List(Release()), "4999"), $"<{Second}>; rel=\"next\"");
            var response = new HttpResponseMessage(status) { ReasonPhrase = TestToken, Content = new StringContent("[]") };
            response.Headers.Add("X-RateLimit-Limit", "60");
            return response;
        }, allowPersonal: true);

        var error = await Assert.ThrowsAsync<UpdateQueryException>(() =>
            source.QueryAsync(TestToken, CancellationToken.None));
        Assert.Equal(failure, error.Failure.ToString());
        Assert.DoesNotContain(TestToken, error.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task PersonalChecksNeverFollowExternalLinksOrExposeTransportDetails()
    {
        var calls = 0;
        using var source = Source(request =>
        {
            Assert.Equal(First, request.RequestUri!.OriginalString);
            Assert.Equal($"Bearer {TestToken}", request.Headers.Authorization?.ToString());
            return ++calls switch
            {
                1 => WithLinks(Personal(List(), "42"), "<https://example.invalid/>; rel=\"next\""),
                2 => Redirect("https://example.invalid/"),
                _ => throw new HttpRequestException(TestToken)
            };
        }, allowPersonal: true);
        Task<MacUpdateQuery> Query() => source.QueryAsync(TestToken, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidDataException>(Query);
        var redirect = await Assert.ThrowsAsync<HttpRequestException>(Query);
        Assert.Equal(HttpStatusCode.Found, redirect.StatusCode);
        var transport = await Assert.ThrowsAsync<HttpRequestException>(Query);
        Assert.DoesNotContain(TestToken, transport.ToString(), StringComparison.Ordinal);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task ReturnsNullForNoPublishedMacRelease()
    {
        var draft = Release("2.0.0");
        draft["draft"] = true;
        var previewDraft = Preview("0.6.2");
        previewDraft["draft"] = true;
        var preview = Release("2.1.0");
        preview["prerelease"] = true;
        var windows = new JsonObject { ["tag_name"] = "v2.0.0", ["draft"] = false, ["prerelease"] = false };
        using var empty = Source(_ => List());
        Assert.Null(await empty.CheckAsync(CancellationToken.None));
        using var source = Source(_ => List(draft, previewDraft, preview, windows, Release("0.6.3"),
            Release("1.0.0"), Preview("1.0.1")));
        Assert.Null(await source.CheckAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("mac-v2.2")]
    [InlineData("mac-v2.2.3.4")]
    [InlineData("mac-v2.2.3-beta")]
    [InlineData("mac-v02.2.3")]
    [InlineData("mac-v2.02.3")]
    [InlineData("mac-v2.2.3 ")]
    [InlineData("mac-v2.2147483648.3")]
    [InlineData("Mac-v2.2.3")]
    [InlineData("v2.2.3")]
    public async Task OnlyCanonicalMacTagsCompeteForUpdates(string tag)
    {
        var other = Release();
        other["tag_name"] = tag;
        var release = Release("2.1.0");
        release["body"] = "## What's Changed\n* Original";
        using var source = Source(_ => List(other, release));
        var result = Assert.IsType<UpdateRelease>(await source.CheckAsync(CancellationToken.None));
        Assert.Equal(new Version(2, 1, 0), result.Version);
        Assert.Empty(result.EnglishNotes);
        Assert.Empty(result.ChineseNotes);
    }

    [Theory]
    [InlineData("draft", null)]
    [InlineData("prerelease", "true")]
    [InlineData("html_url", "https://github.com/Other/StellaTide/releases/tag/mac-v2.1.2")]
    [InlineData("name", "StellaTide-Mac-2.1.2-x64.zip")]
    [InlineData("name", "StellaTide-Mac-Preview-2.1.2-arm64.zip")]
    [InlineData("name", "StellaTide-win-x64.zip")]
    [InlineData("state", "open")]
    [InlineData("size", "123456")]
    [InlineData("browser_download_url", Download + "?sig=example")]
    [InlineData("browser_download_url", Releases + "/download/mac-v2.1.1/StellaTide-Mac-2.1.2-arm64.zip")]
    [InlineData("digest", null)]
    [InlineData("digest", "sha256:deadbeef")]
    [InlineData("digest", "sha256:zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public async Task MalformedNewestStableReleaseDoesNotOfferAnOlderZip(string key, string? value)
    {
        var item = Release();
        var field = item.ContainsKey(key) ? item : item["assets"]![0]!;
        field[key] = value;
        using var source = Source(_ => List(Preview("0.6.2"), Release("2.1.1"), item));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(268435457)]
    public async Task RejectsInvalidPackageSizes(long size)
    {
        var item = Release();
        item["assets"]![0]!["size"] = size;
        using var source = Source(_ => List(item));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("2.0.0", "2.0.0", "2.1.0", 3)]
    [InlineData("2.0.0", "2.0.0", "2.1.0", 2)]
    [InlineData("2.0.0", "2.0.0", "2.1.0", 1)]
    [InlineData("2.0.0", "2.1.0", "2.0.0", 2)]
    [InlineData("2.1.0", "2.0.0", "2.0.0", 2)]
    public async Task OnlyTheHighestStableVersionMustBeUnique(string first, string second, string third, int pageSize)
    {
        JsonNode[] items = [Release(first), Release(second), Release(third)];
        using var source = Source(request => request.RequestUri!.OriginalString switch
        {
            First when pageSize == items.Length => List(items),
            First => WithLinks(List(items[..pageSize]), $"<{Second}>; rel=\"next\""),
            Second => List(items[pageSize..]),
            _ => throw new InvalidOperationException("Unexpected network request.")
        });

        var latest = Assert.IsType<UpdateRelease>(await source.CheckAsync(CancellationToken.None));
        Assert.Equal(new Version(2, 1, 0), latest.Version);
    }

    [Fact]
    public async Task RejectsDuplicateNewestStableReleasesAcrossPages()
    {
        using var source = Source(request => request.RequestUri!.OriginalString switch
        {
            First => WithLinks(List(Release()), $"<{Second}>; rel=\"next\""),
            Second => List(Release(), Release("2.0.0")),
            _ => throw new InvalidOperationException("Unexpected network request.")
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RejectsDuplicateTagsAndAmbiguousPackages()
    {
        using var tags = Source(_ => List(Release(), Release()));
        await Assert.ThrowsAsync<InvalidDataException>(() => tags.CheckAsync(CancellationToken.None));
        var item = Release();
        var assets = item["assets"]!.AsArray();
        assets.Add(assets[0]!.DeepClone());
        using var packages = Source(_ => List(item));
        await Assert.ThrowsAsync<InvalidDataException>(() => packages.CheckAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("http://api.github.com/repos/XingHaiHuShen/StellaTide/releases?per_page=50&page=2")]
    [InlineData("https://api.github.com.invalid/repos/XingHaiHuShen/StellaTide/releases?per_page=50&page=2")]
    [InlineData("https://api.github.com/repositories/1/releases?per_page=50&page=2")]
    [InlineData(Api + "/latest?per_page=50&page=2")]
    [InlineData(Api + "?per_page=50&page=3")]
    [InlineData(Api + "?per_page=50&page=2&extra=1")]
    [InlineData(First)]
    public async Task NeverContactsAnUntrustedOrNonSequentialNextLink(string link)
    {
        using var source = Source(request =>
        {
            Assert.Equal(First, request.RequestUri!.OriginalString);
            return WithLinks(List(Release()), $"<{link}>; rel=\"next\"");
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(CancellationToken.None));
    }

    [Fact]
    public async Task IncompleteScansNeverReturnPartialResults()
    {
        var page = 0;
        using var source = Source(_ => WithLinks(List(Release($"2.0.{++page}")),
            $"<{Api}?page={page + 1}&per_page=50>; rel=\"next\""));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(CancellationToken.None));
        Assert.Equal(10, page);

        using var limited = Source(request => request.RequestUri!.OriginalString == First
            ? WithLinks(List(Release()), $"<{Api}?page=2&per_page=50>; rel=\"next\"")
            : new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var failure = await Assert.ThrowsAsync<UpdateQueryException>(() => limited.CheckAsync(CancellationToken.None));
        Assert.Equal(UpdateQueryFailure.RateLimited, failure.Failure);
    }

    [Fact]
    public async Task NeverFollowsAnAmbiguousLinkHeader()
    {
        var next = $"<{Api}?page=2&per_page=50>; rel=\"next\"";
        foreach (var header in new[] { "malformed", $"{next}, {next}" })
        {
            using var source = Source(request =>
            {
                Assert.Equal(First, request.RequestUri!.OriginalString);
                return WithLinks(List(Release()), header);
            });
            await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(CancellationToken.None));
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[null]")]
    [InlineData("[{\"a\":1,\"a\":2}]")]
    [InlineData("[")]
    public async Task RejectsMalformedResponses(string json)
    {
        using var source = Source(_ => new(HttpStatusCode.OK) { Content = new StringContent(json) });
        await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsOversizedPagesEvenWithoutContentLength(bool declared)
    {
        using var source = Source(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]" + new string(' ', 2 * 1024 * 1024))
            };
            if (!declared) response.Content.Headers.ContentLength = null;
            return response;
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => source.CheckAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RefusesApiRedirectsAndDistinguishesTimeoutsFromCallerCancellation()
    {
        using var redirect = Source(_ => Redirect(First));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => redirect.CheckAsync(CancellationToken.None));
        Assert.Equal(HttpStatusCode.Found, error.StatusCode);
        using var timeout = Source(_ => throw new OperationCanceledException());
        await Assert.ThrowsAsync<TimeoutException>(() => timeout.CheckAsync(CancellationToken.None));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => timeout.CheckAsync(cancel.Token));
    }

    [Theory]
    [InlineData("release-assets.githubusercontent.com")]
    [InlineData("objects.githubusercontent.com")]
    public async Task VerifiesTheZipFromOnePublicCdnRedirectWithoutApiHeaders(string cdn)
    {
        var location = $"https://{cdn}/github-production-release-asset/1/2?sig=test";
        using var source = Source(request =>
        {
            var url = request.RequestUri!.OriginalString;
            if (url == First) return List(Release());
            Assert.Empty(request.Headers.Accept);
            Assert.False(request.Headers.Contains("X-GitHub-Api-Version"));
            if (url == Download) return Redirect(location);
            Assert.Equal(location, url);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) };
        });
        var release = Assert.IsType<UpdateRelease>(await source.CheckAsync(CancellationToken.None));
        var progress = new ProgressProbe();
        await source.DownloadAsync(release, Target, progress, CancellationToken.None);
        Assert.Equal(Payload.Length, progress.Received);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target));
    }

    [Theory]
    [InlineData("1.0.0", "StellaTide-Mac-Preview-1.0.0-arm64.zip")]
    [InlineData("1.0.0", "StellaTide-Mac-1.0.0-arm64.zip")]
    [InlineData("0.6.2", "StellaTide-Mac-0.6.2-arm64.zip")]
    [InlineData("0.6.2", "StellaTide-Mac-Preview-0.6.2-arm64.zip")]
    [InlineData("2.0.0", "StellaTide-Mac-Preview-2.0.0-arm64.zip")]
    [InlineData("2.0.0", "StellaTide-win-x64.zip")]
    public async Task RejectsUnsupportedVersionsAndMismatchedPackagesBeforeDownloading(string version, string name)
    {
        var invalid = Package with
        {
            Version = Version.Parse(version),
            DownloadUri = new Uri($"{Releases}/download/mac-v{version}/{name}")
        };
        using var source = Source(_ => throw new InvalidOperationException("Unexpected network request."));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.DownloadAsync(invalid, Target, null, CancellationToken.None));
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public async Task RejectsOtherSourcesAndNeverPublishesCorruptBytes()
    {
        using var source = Source(request =>
        {
            Assert.Equal(Download, request.RequestUri!.OriginalString);
            var corrupt = new byte[Payload.Length];
            corrupt[0] = 1;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(corrupt) };
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => source.DownloadAsync(
            Package with { Version = new Version(2, 1, 3) }, Target, null, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.DownloadAsync(Package, Target, null, CancellationToken.None));
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public async Task FailedNativeHandoffRemovesTheVerifiedPartWithoutPublishingIt()
    {
        var attempted = false;
        using var source = new MacGitHubUpdates(new Handler(_ =>
            new(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) }), (temporary, target, _) =>
        {
            Assert.Equal(Target, target);
            Assert.False(File.Exists(target));
            Assert.EndsWith(".part", temporary, StringComparison.Ordinal);
            Assert.Equal(Payload, File.ReadAllBytes(temporary));
            attempted = true;
            throw new IOException("Synthetic handoff failure.");
        });
        await Assert.ThrowsAsync<IOException>(() => source.DownloadAsync(Package, Target, null, CancellationToken.None));
        Assert.True(attempted);
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public async Task CancellationBeforeHandoffSkipsCommitAndCleansThePartialFile()
    {
        using var cancellation = new CancellationTokenSource();
        using var source = new MacGitHubUpdates(new Handler(_ =>
            new(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) }),
            (_, _, _) => throw new InvalidOperationException("Unexpected file handoff."));
        var progress = new ProgressProbe(cancellation.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            source.DownloadAsync(Package, Target, progress, cancellation.Token));
        Assert.True(progress.Received > 0);
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Theory]
    [InlineData("http://release-assets.githubusercontent.com/github-production-release-asset/1")]
    [InlineData("https://example.invalid/github-production-release-asset/1")]
    [InlineData("https://objects.githubusercontent.com/other/path")]
    public async Task NeverContactsUnexpectedDownloadRedirects(string url)
    {
        using var source = Source(request =>
        {
            Assert.Equal(Download, request.RequestUri!.OriginalString);
            return Redirect(url);
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => source.DownloadAsync(Package, Target, null, CancellationToken.None));
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    private static JsonObject Preview(string version) => Release(version, prerelease: true);

    private static JsonObject Release(string version = "2.1.2", bool prerelease = false)
    {
        string name = prerelease ? $"StellaTide-Mac-Preview-{version}-arm64.zip" : $"StellaTide-Mac-{version}-arm64.zip";
        return new JsonObject
        {
            ["tag_name"] = $"mac-v{version}",
            ["draft"] = false,
            ["prerelease"] = prerelease,
            ["html_url"] = $"{Releases}/tag/mac-v{version}",
            ["body"] = "## 更新内容\n- 更新\n\n## What’s new\n- Updated\n\n## 安装\n- Extract",
            ["assets"] = new JsonArray(new JsonObject
            {
                ["name"] = name,
                ["state"] = "uploaded",
                ["size"] = Payload.Length,
                ["digest"] = "sha256:" + Hash.ToUpperInvariant(),
                ["browser_download_url"] = $"{Releases}/download/mac-v{version}/{name}"
            })
        };
    }

    private static HttpResponseMessage List(params JsonNode[] items) =>
        new(HttpStatusCode.OK) { Content = new StringContent(new JsonArray(items).ToJsonString()) };

    private static HttpResponseMessage Personal(HttpResponseMessage response, string remaining)
    {
        response.Headers.Add("X-RateLimit-Limit", "5000");
        response.Headers.Add("X-RateLimit-Remaining", remaining);
        return response;
    }

    private static HttpResponseMessage WithLinks(HttpResponseMessage response, string header)
    {
        response.Headers.Add("Link", header);
        return response;
    }

    private static HttpResponseMessage Redirect(string url) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(url) } };

    private static MacGitHubUpdates Source(Func<HttpRequestMessage, HttpResponseMessage> respond, bool allowPersonal = false) =>
        new(new Handler(respond, allowPersonal));

    private sealed class ProgressProbe(Action? onReport = null) : IProgress<long>
    {
        internal long Received { get; private set; }
        public void Report(long value)
        {
            Received = value;
            onReport?.Invoke();
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond, bool allowPersonal = false)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("StellaTide", request.Headers.UserAgent.ToString());
            if (!allowPersonal || request.RequestUri!.OriginalString is not (First or Second))
                Assert.False(request.Headers.Contains("Authorization"));
            Assert.False(request.Headers.Contains("Cookie"));
            return Task.FromResult(respond(request));
        }
    }
}
