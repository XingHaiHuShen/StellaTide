using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Updates;
using StellaTide.Infrastructure.Windows;

namespace StellaTide.Tests;

public sealed class GitHubUpdateSourceTests : IDisposable
{
    private const string Latest = "https://api.github.com/repos/XingHaiHuShen/StellaTide/releases/latest";
    private const string TestToken = "github_pat_example";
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

            ## 更新内容

            - 侧边对话
            - 版本检查

            ## What’s new

            - Side chats
            - Version checks

            ## 安装 · Installation
            - Extract the ZIP
            """;
        using var source = Source(request =>
        {
            Assert.Equal(Latest, request.RequestUri!.OriginalString);
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("application/vnd.github+json", request.Headers.Accept.Single().MediaType);
            return Json(data);
        });
        var release = await source.GetLatestAsync(CancellationToken.None);
        Assert.Equal("GitHub", source.Name);
        Assert.Equal(new Version(1, 10, 0), release.Version);
        Assert.Equal($"{Releases}/tag/v1.10.0", GitHubReleaseLauncher.ReleaseUrl(release.Version));
        Assert.Equal($"• Side chats{Environment.NewLine}• Version checks", release.EnglishNotes);
        Assert.Equal($"• 侧边对话{Environment.NewLine}• 版本检查", release.ChineseNotes);
        Assert.Equal(Package.Length, release.Size);
        Assert.Equal(Hash, release.Sha256);
        Assert.Equal(Download, release.DownloadUri.OriginalString);
        Assert.Null(release.Quota);
    }

    [Fact]
    public void ManualDownloadFallsBackToReleasesWithoutAWindowsVersion()
    {
        Assert.Equal(Releases, GitHubReleaseLauncher.ReleaseUrl(null));
        Assert.Equal(Releases, GitHubReleaseLauncher.ReleaseUrl(new Version(1, 2)));
        Assert.Equal(Releases, GitHubReleaseLauncher.ReleaseUrl(new Version(1, 2, 3, 4)));
    }

    [Fact]
    public async Task MissingOrInvalidTranslationNeverShowsTheOtherLanguage()
    {
        var data = Metadata();
        data["body"] = "## What’s new\r\n\r\n- English only\r\n## 更新内容\r\ninvalid";
        using var source = Source(_ => Json(data));
        var release = await source.GetLatestAsync(CancellationToken.None);
        Assert.Equal("• English only", release.EnglishNotes);
        Assert.Empty(release.ChineseNotes);

        data["body"] = "## 更新内容\n- 仅中文\n";
        release = await source.GetLatestAsync(CancellationToken.None);
        Assert.Empty(release.EnglishNotes);
        Assert.Equal("• 仅中文", release.ChineseNotes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Unstructured release body")]
    [InlineData("## What's Changed\n* Fix by @user in https://github.com/XingHaiHuShen/StellaTide/pull/13")]
    [InlineData("## 更新内容\n- \n## What’s new\n* Old")]
    [InlineData("## 更新内容\n- 第一项\n## 更新内容\n- 第二项")]
    public async Task LegacyOrAmbiguousNotesDoNotHideAnOtherwiseValidUpdate(string? body)
    {
        var data = Metadata();
        data["body"] = body;
        using var source = Source(_ => Json(data));
        var release = await source.GetLatestAsync(CancellationToken.None);
        Assert.Empty(release.EnglishNotes);
        Assert.Empty(release.ChineseNotes);
        Assert.Equal(Download, release.DownloadUri.OriginalString);
    }

    [Fact]
    public async Task IgnoresUnrelatedAssetsBeforeAndAfterTheWindowsPackage()
    {
        var data = Metadata();
        var assets = data["assets"]!.AsArray();
        assets.Insert(0, new JsonObject { ["name"] = "StellaTide-Bridge-0.3.0.zip" });
        assets.Add(new JsonObject { ["name"] = "other.zip" });
        using var source = Source(_ => Json(data));

        var release = await source.GetLatestAsync(CancellationToken.None);

        Assert.Equal(Download, release.DownloadUri.OriginalString);
        Assert.Equal(Hash, release.Sha256);
    }

    [Fact]
    public async Task OnlyPersonalMetadataRequestsCarryTheBearerToken()
    {
        var checks = 0;
        using var source = Source(request =>
        {
            var url = request.RequestUri!.OriginalString;
            if (url == Download) return Redirect(Cdn);
            if (url == Cdn) return Bytes(Package);
            Assert.Equal(Latest, url);
            Assert.Equal("2026-03-10", Assert.Single(request.Headers.GetValues("X-GitHub-Api-Version")));
            if (++checks == 1)
            {
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.Equal(TestToken, request.Headers.Authorization?.Parameter);
                return WithQuota("5000", "4999");
            }
            Assert.Null(request.Headers.Authorization);
            return WithQuota("60", "58");
        });
        var personal = await source.GetPersonalLatestAsync(TestToken, CancellationToken.None);
        Assert.Equal(new UpdateQuota(4999, 5000), personal.Quota);
        Assert.DoesNotContain(TestToken, personal.ToString(), StringComparison.Ordinal);
        await DownloadAsync(source, personal);
        Assert.Equal(Package, await File.ReadAllBytesAsync(Target));
        var anonymous = await source.GetLatestAsync(CancellationToken.None);
        Assert.Equal(new UpdateQuota(58, 60), anonymous.Quota);
        Assert.Equal(2, checks);
    }

    [Theory]
    [InlineData("")]
    [InlineData("github_pat_")]
    [InlineData("ghp_")]
    [InlineData("another_service_key")]
    [InlineData("gho_example")]
    [InlineData("GHp_example")]
    [InlineData("github_pat_example.with.dots")]
    [InlineData("ghp_example_invalíd")]
    [InlineData("ghp_with spaces")]
    [InlineData("github_pat_example\r\nX-Unexpected: value")]
    public async Task UnrelatedOrMalformedTokensNeverReachTheNetwork(string token)
    {
        using var source = Source(_ => throw new InvalidOperationException("Unexpected network request."));
        var error = await Assert.ThrowsAsync<UpdateQueryException>(() =>
            source.GetPersonalLatestAsync(token, CancellationToken.None));
        Assert.Equal(UpdateQueryFailure.InvalidToken, error.Failure);
    }

    [Fact]
    public async Task SupportsBothPersonalTokenFormatsWithoutDependingOnExactGitHubLengths()
    {
        const string prefix = "github_pat_";
        var maximum = prefix + new string('a', 4096 - prefix.Length);
        var count = 0;
        using var source = Source(_ =>
        {
            count++;
            return WithQuota("5000", "42");
        });
        await source.GetPersonalLatestAsync("ghp_example_A9", CancellationToken.None);
        await source.GetPersonalLatestAsync(maximum, CancellationToken.None);
        var error = await Assert.ThrowsAsync<UpdateQueryException>(() =>
            source.GetPersonalLatestAsync(maximum + "x", CancellationToken.None));
        Assert.Equal(UpdateQueryFailure.InvalidToken, error.Failure);
        Assert.Equal(2, count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("60")]
    [InlineData("0")]
    [InlineData("invalid")]
    [InlineData("5000, 60")]
    [InlineData("2147483648")]
    public async Task AnAnonymousOrInvalidQuotaCannotProveAuthentication(string? limit)
    {
        using var source = Source(_ => WithQuota(limit, "59"));
        var error = await Assert.ThrowsAsync<UpdateQueryException>(() =>
            source.GetPersonalLatestAsync(TestToken, CancellationToken.None));
        Assert.Equal(UpdateQueryFailure.Unverified, error.Failure);
    }

    [Fact]
    public async Task PersonalChecksRejectDuplicateLimitsAndInvalidPackages()
    {
        using var duplicate = Source(_ =>
        {
            var response = WithQuota("5000", "1000");
            response.Headers.Add("X-RateLimit-Limit", "5000");
            return response;
        });
        var error = await Assert.ThrowsAsync<UpdateQueryException>(() =>
            duplicate.GetPersonalLatestAsync(TestToken, CancellationToken.None));
        Assert.Equal(UpdateQueryFailure.Unverified, error.Failure);
        using var invalid = Source(_ =>
        {
            var data = Metadata();
            data["assets"]![0]!["digest"] = null;
            var response = Json(data);
            response.Headers.Add("X-RateLimit-Limit", "5000");
            return response;
        });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            invalid.GetPersonalLatestAsync(TestToken, CancellationToken.None));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("-1")]
    [InlineData("15001")]
    public async Task AVerifiedResponseOmitsAnUnknownOrInconsistentRemainingCount(string? remaining)
    {
        using var source = Source(_ => WithQuota("15000", remaining));
        var result = await source.GetPersonalLatestAsync(TestToken, CancellationToken.None);
        Assert.Null(result.Quota);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task OnlyAPersonalUnauthorizedResponseRejectsTheCredential(HttpStatusCode status, bool personal)
    {
        var count = 0;
        using var source = Source(_ =>
        {
            count++;
            return new HttpResponseMessage(status) { ReasonPhrase = TestToken, Content = new StringContent(TestToken) };
        });
        var error = await Assert.ThrowsAsync<UpdateQueryException>(() => personal
            ? source.GetPersonalLatestAsync(TestToken, CancellationToken.None)
            : source.GetLatestAsync(CancellationToken.None));
        Assert.Equal(personal && status == HttpStatusCode.Unauthorized
            ? UpdateQueryFailure.InvalidToken : UpdateQueryFailure.Denied, error.Failure);
        Assert.Equal(1, count);
        Assert.DoesNotContain(TestToken, error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    public async Task ExhaustedQuotaHonorsTheLaterHourlyReset(HttpStatusCode status, bool personal)
    {
        var reset = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 900;
        using var source = Source(_ =>
        {
            var response = new HttpResponseMessage(status);
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset", reset.ToString(CultureInfo.InvariantCulture));
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
            return response;
        });
        var error = await Assert.ThrowsAsync<UpdateQueryException>(() => personal
            ? source.GetPersonalLatestAsync(TestToken, CancellationToken.None)
            : source.GetLatestAsync(CancellationToken.None));
        Assert.Equal(UpdateQueryFailure.RateLimited, error.Failure);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(reset), error.RetryAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SecondaryLimitUsesRetryAfterEvenWithRemainingQuota(bool absolute)
    {
        var start = DateTimeOffset.UtcNow;
        var date = DateTimeOffset.FromUnixTimeSeconds(start.ToUnixTimeSeconds() + 90);
        using var source = Source(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.Add("X-RateLimit-Remaining", "42");
            response.Headers.Add("X-RateLimit-Reset", start.AddHours(1).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
            response.Headers.RetryAfter = absolute
                ? new RetryConditionHeaderValue(date)
                : new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
            return response;
        });
        var error = await Assert.ThrowsAsync<UpdateQueryException>(() => source.GetLatestAsync(CancellationToken.None));
        Assert.Equal(UpdateQueryFailure.RateLimited, error.Failure);
        if (absolute) Assert.Equal(date, error.RetryAt);
        else Assert.InRange(error.RetryAt!.Value, start.AddSeconds(90), DateTimeOffset.UtcNow.AddSeconds(90));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("9223372036854775807")]
    [InlineData("0")]
    public async Task MissingOrInvalidResetDoesNotHideALimit(string? reset)
    {
        using var source = Source(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (reset is not null)
            {
                response.Headers.Add("X-RateLimit-Remaining", "0");
                response.Headers.Add("X-RateLimit-Reset", reset);
            }
            return response;
        });
        var error = await Assert.ThrowsAsync<UpdateQueryException>(() => source.GetLatestAsync(CancellationToken.None));
        Assert.Equal(UpdateQueryFailure.RateLimited, error.Failure);
        Assert.Null(error.RetryAt);
    }

    [Fact]
    public async Task PersonalChecksNeverFollowRedirectsOrSurfaceTransportDetails()
    {
        using var redirect = Source(request =>
        {
            Assert.Equal(Latest, request.RequestUri!.OriginalString);
            return Redirect(Cdn);
        });
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            redirect.GetPersonalLatestAsync(TestToken, CancellationToken.None));
        using var failed = Source(_ => throw new HttpRequestException(TestToken));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            failed.GetPersonalLatestAsync(TestToken, CancellationToken.None));
        Assert.DoesNotContain(TestToken, error.ToString(), StringComparison.Ordinal);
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

    [Fact]
    public async Task AcceptsProjectVersionAndPackagedRelease()
    {
        var version = typeof(GitHubUpdateSource).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        var data = Metadata("v" + version);

        // The packaging pass supplies the Windows archive and release notes. Ordinary unit tests only
        // exercise the built version, independent of any stale local artifacts.
        var root = Environment.GetEnvironmentVariable("STELLATIDE_VERIFY_RELEASE_ROOT");
        if (root is not null)
        {
            var project = XDocument.Load(Path.Combine(root, "src", "StellaTide", "StellaTide.csproj"));
            Assert.Equal(version, Assert.Single(project.Descendants("Version")).Value);
            var path = Path.Combine(root, "artifacts", "release", Asset);
            data["body"] = await File.ReadAllTextAsync(Path.Combine(root, "artifacts", "release", "release-notes.md"));
            using var file = File.OpenRead(path);
            var asset = data["assets"]![0]!;
            asset["size"] = file.Length;
            asset["digest"] = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(file));
        }

        using var source = Source(_ => Json(data));
        var release = await source.GetLatestAsync(CancellationToken.None);
        Assert.Equal(version, release.Version.ToString());
        if (root is null) return;

        Assert.Contains($"({release.DownloadUri.OriginalString})", data["body"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.NotEmpty(release.EnglishNotes);
        Assert.NotEmpty(release.ChineseNotes);
        Assert.NotEqual(release.EnglishNotes, release.ChineseNotes);
        var directory = Path.Combine(root, "artifacts", "release");
        var actual = WindowsUpdatePackage.Extract(Path.Combine(directory, Asset), release, new Version(0, 0),
            _directory.FullName, CancellationToken.None);
        var expected = WindowsUpdateFiles.Names.ToArray().SelectMany(name =>
        {
            var folder = name == WindowsUpdateFiles.Executable ? Path.Combine(directory, "win-x64") : root;
            using var file = File.OpenRead(Path.Combine(folder, name));
            return SHA256.HashData(file);
        });
        Assert.Equal(expected, actual);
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
        var node = data.ContainsKey(field) ? data : data["assets"]![0]!.AsObject();
        node[field] = JsonNode.Parse(value);
        using var source = Source(_ => Json(data));
        await Assert.ThrowsAsync<InvalidDataException>(() => source.GetLatestAsync(CancellationToken.None));
    }

    [Fact]
    public async Task DuplicatePackagesAndOversizedOrMalformedResponsesAreRejected()
    {
        var data = Metadata();
        var assets = data["assets"]!.AsArray();
        assets.Add(assets[0]!.DeepClone());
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
        Assert.Empty(release.EnglishNotes);
        Assert.Empty(release.ChineseNotes);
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

    private static JsonObject Metadata(string tag = "v1.10.0") => new()
    {
        ["tag_name"] = tag,
        ["draft"] = false,
        ["prerelease"] = false,
        ["html_url"] = Releases + "/tag/" + tag,
        ["body"] = "Notes",
        ["assets"] = new JsonArray(
            new JsonObject
            {
                ["name"] = Asset,
                ["state"] = "uploaded",
                ["size"] = Package.Length,
                ["digest"] = "sha256:" + Hash.ToUpperInvariant(),
                ["browser_download_url"] = $"{Releases}/download/{tag}/{Asset}"
            })
    };

    private static UpdateRelease Release() => new(new Version(1, 10, 0), "Notes", Package.Length, Hash, new Uri(Download));

    private Task DownloadAsync(GitHubUpdateSource source, UpdateRelease? release = null) =>
        source.DownloadAsync(release ?? Release(), Target, null, CancellationToken.None);

    private static HttpResponseMessage Json(JsonObject data) =>
        new(HttpStatusCode.OK) { Content = new StringContent(data.ToJsonString()) };

    private static HttpResponseMessage WithQuota(string? limit, string? remaining)
    {
        var response = Json(Metadata());
        if (limit is not null) response.Headers.Add("X-RateLimit-Limit", limit);
        if (remaining is not null) response.Headers.Add("X-RateLimit-Remaining", remaining);
        return response;
    }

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
            if (request.RequestUri!.OriginalString != Latest) Assert.False(request.Headers.Contains("Authorization"));
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Equal("StellaTide", request.Headers.UserAgent.ToString());
            return Task.FromResult(respond(request));
        }
    }
}
