using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Updates;

namespace StellaTide.Tests;

public sealed class GitHubUpdateSourceTests : IDisposable
{
    private const string Releases = "https://github.com/XingHaiHuShen/StellaTide/releases";
    private const string Asset = "StellaTide-win-x64.zip";
    private const string Download = $"{Releases}/download/v1.10.0/{Asset}";
    private const string Cdn = "https://release-assets.githubusercontent.com/github-production-release-asset/1/2?sig=test";
    private static readonly byte[] Package = new byte[144_123];
    private static readonly string Hash = Convert.ToHexStringLower(SHA256.HashData(Package));
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("StellaTide.Tests.GitHub.");
    private string Target => Path.Combine(_directory.FullName, "update.zip");

    public void Dispose() => _directory.Delete(recursive: true);

    [Fact]
    public async Task SelectsMainPackageAndShowsChangesFromTheStablePublicRelease()
    {
        var data = Metadata();
        data["body"] = $"""
            ## 下载 · Downloads
            **[StellaTide]({Download})**
            ## What's Changed
            * Side chats by @user in https://github.com/XingHaiHuShen/StellaTide/pull/13
            * 版本检查
            **Full Changelog**: https://github.com/XingHaiHuShen/StellaTide/compare/...
            """;
        using var source = Source(request =>
        {
            Assert.Equal("https://api.github.com/repos/XingHaiHuShen/StellaTide/releases/latest",
                request.RequestUri!.OriginalString);
            Assert.Equal("application/vnd.github+json", request.Headers.Accept.Single().MediaType);
            return Json(data);
        });
        var release = await source.GetLatestAsync(CancellationToken.None);
        Assert.Equal("GitHub", source.Name);
        Assert.Equal(new Version(1, 10, 0), release.Version);
        Assert.Equal($"• Side chats{Environment.NewLine}• 版本检查", release.Notes);
        Assert.Equal(Package.Length, release.Size);
        Assert.Equal(Hash, release.Sha256);
        Assert.Equal(Download, release.DownloadUri.OriginalString);
    }

    [Theory]
    [InlineData("v1.0")]
    [InlineData("v1.0.0.0")]
    [InlineData("v1.0.0-beta.1")]
    [InlineData("v1.0.0+dev")]
    [InlineData("v1.00.0")]
    [InlineData("v1.0.0 ")]
    [InlineData("1.0.0")]
    [InlineData("v2147483648.0.0")]
    public async Task RejectsNonCanonicalVersionsEvenIfTheUrlsMatch(string tag)
    {
        var data = Metadata().ToJsonString().Replace("v1.10.0", tag, StringComparison.Ordinal);
        using var source = Source(_ => new(HttpStatusCode.OK) { Content = new StringContent(data) });
        await Assert.ThrowsAsync<InvalidDataException>(() => source.GetLatestAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("draft", "true")]
    [InlineData("prerelease", "true")]
    [InlineData("prerelease", "null")]
    [InlineData("html_url", "\"https://github.com/other/StellaTide/releases/tag/v1.10.0\"")]
    [InlineData("assets", "[]")]
    [InlineData("assets", "null")]
    [InlineData("name", "\"StellaTide-Bridge-0.2.2.zip\"")]
    [InlineData("state", "\"new\"")]
    [InlineData("size", "-1")]
    [InlineData("size", "0")]
    [InlineData("size", "268435457")]
    [InlineData("digest", "null")]
    [InlineData("digest", "\"sha256:abcd\"")]
    [InlineData("digest", "\"sha256:zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz\"")]
    [InlineData("browser_download_url", "\"https://github.com/XingHaiHuShen/StellaTide/releases/download/v1.9.0/StellaTide-win-x64.zip\"")]
    public async Task RejectsIncompleteOrUntrustedMetadata(string field, string value)
    {
        var data = Metadata();
        var node = data.ContainsKey(field) ? data : data["assets"]![1]!.AsObject();
        node[field] = JsonNode.Parse(value);
        using var source = Source(_ => Json(data));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.GetLatestAsync(CancellationToken.None));
    }

    [Fact]
    public async Task DuplicatePackagesAndOversizedOrMalformedResponsesAreRejected()
    {
        var data = Metadata();
        var assets = data["assets"]!.AsArray();
        assets.Add(assets[1]!.DeepClone());
        foreach (var json in new[] { data.ToJsonString(), new string(' ', 256 * 1024) + Metadata().ToJsonString(), "{" })
        {
            using var source = Source(_ => new(HttpStatusCode.OK) { Content = new StringContent(json) });
            await Assert.ThrowsAsync<InvalidDataException>(() => source.GetLatestAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task VerifiedDownloadLivesUntilTheCallerReleasesIt()
    {
        using var source = Source(_ => Bytes(Package));
        string archive;
        long received = 0;
        using (var download = await source.DownloadAsync(Release(), new ProgressProbe(bytes => received = bytes),
            CancellationToken.None))
        {
            archive = download.ArchivePath;
            Assert.Equal(Package.Length, received);
            Assert.Equal(Package, await File.ReadAllBytesAsync(archive));
        }
        Assert.False(File.Exists(archive));
    }

    [Fact]
    public async Task FollowsOneTrustedRedirectAndPublishesOnlyTheVerifiedZip()
    {
        using var source = Source(request => request.RequestUri!.OriginalString switch
        {
            Download => Redirect(Cdn),
            Cdn => Bytes(Package),
            _ => Json(Metadata())
        });
        var release = await source.GetLatestAsync(CancellationToken.None);
        Assert.Equal("Notes", release.Notes);
        long previous = 0;
        await source.DownloadAsync(release, Target, new ProgressProbe(received =>
        {
            Assert.False(File.Exists(Target));
            Assert.InRange(received, previous + 1, release.Size);
            previous = received;
        }), CancellationToken.None);
        Assert.Equal(release.Size, previous);
        Assert.Equal(Target, Assert.Single(_directory.GetFiles()).FullName);
        Assert.Equal(Package, await File.ReadAllBytesAsync(Target));
    }

    [Theory]
    [InlineData("http://release-assets.githubusercontent.com/github-production-release-asset/1")]
    [InlineData("https://release-assets.githubusercontent.com.invalid/github-production-release-asset/1")]
    [InlineData("https://guest@release-assets.githubusercontent.com/github-production-release-asset/1")]
    [InlineData("https://release-assets.githubusercontent.com:4433/github-production-release-asset/1")]
    [InlineData("https://release-assets.githubusercontent.com/other/1")]
    [InlineData("/redirect")]
    public async Task DoesNotContactAnUntrustedRedirect(string location)
    {
        using var source = Source(request =>
        {
            Assert.Equal(Download, request.RequestUri!.OriginalString);
            return Redirect(location);
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => DownloadAsync(source));
        Assert.Empty(_directory.GetFiles());
    }

    [Fact]
    public async Task RejectsFurtherRedirectsWithoutContactingAnotherHost()
    {
        using var source = Source(request => request.RequestUri!.OriginalString switch
        {
            Download => Redirect(Cdn),
            Cdn => Redirect("https://example.invalid/package.zip"),
            _ => throw new InvalidOperationException("Unexpected network request.")
        });
        await Assert.ThrowsAsync<HttpRequestException>(() => DownloadAsync(source));
        Assert.Empty(_directory.GetFiles());
    }

    [Fact]
    public async Task RejectsCrossSourcePackagesAndNeverOverwritesExistingFiles()
    {
        using var source = Source(_ => throw new InvalidOperationException("Unexpected network request."));
        await Assert.ThrowsAsync<InvalidDataException>(() => DownloadAsync(source, Release() with { DownloadUri = new Uri(Cdn) }));
        await File.WriteAllTextAsync(Target, "existing");
        await Assert.ThrowsAsync<IOException>(() => DownloadAsync(source));
        Assert.Equal("existing", await File.ReadAllTextAsync(Target));
    }

    [Fact]
    public async Task PreservesAnUnrelatedFileCreatedDuringTheDownload()
    {
        using var source = Source(_ => Bytes(Package));
        await Assert.ThrowsAsync<IOException>(() => source.DownloadAsync(Release(), Target, new ProgressProbe(bytes =>
        {
            if (bytes == Package.Length)
            {
                File.WriteAllText(Target, "unrelated");
            }
        }), CancellationToken.None));
        Assert.Equal("unrelated", await File.ReadAllTextAsync(Target));
        Assert.Single(_directory.GetFiles());
    }

    [Theory]
    [InlineData(144122)]
    [InlineData(144123)]
    [InlineData(144124)]
    public async Task IncorrectLengthOrDigestNeverLeavesAFile(int actualSize)
    {
        var bytes = new byte[actualSize];
        bytes[0] = 1;
        using var source = Source(_ =>
        {
            var response = Bytes(bytes);
            response.Content.Headers.ContentLength = null;
            return response;
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => DownloadAsync(source));
        Assert.Empty(_directory.GetFiles());
    }

    [Fact]
    public async Task CancellationRemovesPartialDownloadsAndRemainsDistinctFromTimeout()
    {
        using var cancellation = new CancellationTokenSource();
        using var source = Source(_ => Bytes(Package));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.DownloadAsync(Release(), Target,
            new ProgressProbe(_ => cancellation.Cancel()), cancellation.Token));
        Assert.Empty(_directory.GetFiles());
        using var timeout = Source(_ => throw new OperationCanceledException());
        await Assert.ThrowsAsync<TimeoutException>(() => timeout.GetLatestAsync(CancellationToken.None));
        await Assert.ThrowsAsync<TimeoutException>(() => DownloadAsync(timeout));
    }

    [Fact]
    public async Task DownloadFailureDoesNotExposeSignedLocations()
    {
        using var source = Source(request => request.RequestUri!.OriginalString == Download
            ? Redirect(Cdn)
            : throw new HttpRequestException(Cdn, null, HttpStatusCode.Forbidden));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => DownloadAsync(source));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.DoesNotContain("sig=test", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(_directory.GetFiles());
    }

    private static JsonObject Metadata() => new()
    {
        ["tag_name"] = "v1.10.0",
        ["draft"] = false,
        ["prerelease"] = false,
        ["html_url"] = Releases + "/tag/v1.10.0",
        ["body"] = "Notes",
        ["assets"] = new JsonArray(
            new JsonObject { ["name"] = "StellaTide-Bridge-0.2.2.zip" },
            new JsonObject
            {
                ["name"] = Asset,
                ["state"] = "uploaded",
                ["size"] = Package.Length,
                ["digest"] = "sha256:" + Hash.ToUpperInvariant(),
                ["browser_download_url"] = Download
            })
    };

    private static UpdateRelease Release() => new(new Version(1, 10, 0), "Notes", Package.Length, Hash, new Uri(Download));

    private Task DownloadAsync(GitHubUpdateSource source, UpdateRelease? release = null) =>
        source.DownloadAsync(release ?? Release(), Target, null, CancellationToken.None);

    private static HttpResponseMessage Json(JsonObject data) =>
        new(HttpStatusCode.OK) { Content = new StringContent(data.ToJsonString()) };

    private static HttpResponseMessage Bytes(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static HttpResponseMessage Redirect(string url) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) } };

    private static GitHubUpdateSource Source(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new Handler(respond));

    private sealed class ProgressProbe(Action<long> record) : IProgress<long>
    {
        public void Report(long value) => record(value);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Equal("StellaTide", request.Headers.UserAgent.ToString());
            return Task.FromResult(respond(request));
        }
    }
}
