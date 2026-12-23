using System.Net;
using System.Security.Cryptography;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Updates;

namespace StellaTide.Core.Tests;

public sealed class UpdatePackageDownloaderTests : IDisposable
{
    private const string Asset = "https://origin.invalid/preview.zip";
    private const string Cdn = "https://cdn.invalid/asset?sig=synthetic-";
    private static readonly byte[] Package = [1, 2, 3, 4];
    private static readonly UpdateRelease Release = new(new Version(0, 2, 1), "", Package.Length,
        Convert.ToHexStringLower(SHA256.HashData(Package)), new Uri(Asset));
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("StellaTide.Tests.Download.");
    private string Target => Path.Combine(_folder.FullName, "preview.zip");

    public void Dispose()
    {
        foreach (var file in _folder.GetFiles()) file.Delete();
        _folder.Delete();
    }

    [Theory]
    [InlineData(2L)]
    [InlineData(null)]
    public async Task ResumeObtainsAFreshRedirectAndSendsTheRangeToBothHosts(long? length)
    {
        await DownloadAsync(() => Partial(length: length));
        Assert.Equal(Package, await File.ReadAllBytesAsync(Target));
        Assert.Equal(Target, Assert.Single(_folder.GetFiles()).FullName);
    }

    [Fact]
    public async Task FullResponseIgnoringTheRangeReplacesThePartialBytesAndHash()
    {
        await DownloadAsync(() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Package) });
        Assert.Equal(Package, await File.ReadAllBytesAsync(Target));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bytes 1-2/4")]
    [InlineData("bytes 2-2/4")]
    [InlineData("bytes 2-3/5")]
    [InlineData("bytes 2-3/*")]
    [InlineData("items 2-3/4")]
    [InlineData("bytes 2-3/4", 1L)]
    public async Task RefusesInvalidRangesEvenWhenTheBytesWouldMatch(string? range, long length = 2)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => DownloadAsync(() => Partial(range, length)));
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public async Task AValidFirstRangeCannotHideAConflictingSecondHeader()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => DownloadAsync(() =>
        {
            var response = Partial();
            Assert.True(response.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-1/4"));
            return response;
        }));
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public async Task RejectsAnUnsolicitedPartialResponse()
    {
        using var client = new HttpClient(new ResponseHandler(() =>
            Partial("bytes 0-3/4", Package.Length, Package)));
        await Assert.ThrowsAsync<InvalidDataException>(() => UpdatePackageDownloader.DownloadAsync(
            client, Release, Target, null, AllowCdn, CancellationToken.None, retryOnce: true,
            onRetry: _ => Assert.Fail("Unexpected retry.")));
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Theory]
    [InlineData("bad")]
    [InlineData("4", "2")]
    public async Task RejectsInvalidOrAmbiguousContentLengths(params string[] lengths)
    {
        using var client = new HttpClient(new ResponseHandler(() =>
        {
            var body = new ByteArrayContent(Package);
            Assert.True(body.Headers.TryAddWithoutValidation("Content-Length", lengths));
            return new(HttpStatusCode.OK) { Content = body };
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => UpdatePackageDownloader.DownloadAsync(
            client, Release, Target, null, AllowCdn, CancellationToken.None, retryOnce: true,
            onRetry: _ => Assert.Fail("Unexpected retry.")));
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public async Task ResumeRejectsAnUntrustedRedirectBeforeSendingAnotherRequest()
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            DownloadAsync(() => throw new InvalidOperationException("Unexpected request."),
                redirect: "https://cdn.invalid.example/asset?sig=synthetic-secret"));
        Assert.DoesNotContain("synthetic-", error.ToString());
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public async Task ResumedBytesMustPassTheOriginalDigest()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => DownloadAsync(() => Partial(bytes: [3, 9])));
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public async Task CancellingAtTheRetryBoundaryRemovesThePartialFile()
    {
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DownloadAsync(
            () => throw new InvalidOperationException("Unexpected request."), onRetry: _ => cancellation.Cancel(),
            token: cancellation.Token));
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public async Task DownloadsWithoutOptInNeverRetryOrExposeTheSignedUrl()
    {
        using var client = new HttpClient(new Handler(() =>
            throw new InvalidOperationException("Unexpected retry."), Cdn + "new"));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            UpdatePackageDownloader.DownloadAsync(client, Release, Target, null, AllowCdn, CancellationToken.None));
        Assert.DoesNotContain("synthetic-", error.ToString());
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    private static bool AllowCdn(Uri uri) => uri.Host == "cdn.invalid";

    private async Task DownloadAsync(Func<HttpResponseMessage> resume, string redirect = Cdn + "new",
        Action<long>? onRetry = null, CancellationToken token = default)
    {
        using var client = new HttpClient(new Handler(resume, redirect));
        await UpdatePackageDownloader.DownloadAsync(client, Release, Target, null, AllowCdn, token,
            retryOnce: true, onRetry: onRetry);
    }

    private static HttpResponseMessage Partial(string? range = "bytes 2-3/4", long? length = 2, byte[]? bytes = null)
    {
        var content = new ByteArrayContent(bytes ?? Package[2..]);
        content.Headers.ContentLength = length;
        if (range != null) content.Headers.Add("Content-Range", range);
        return new(HttpStatusCode.PartialContent) { Content = content };
    }

    private sealed class ResponseHandler(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response());
    }

    private sealed class Handler(Func<HttpResponseMessage> resume, string redirect) : HttpMessageHandler
    {
        private int _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var call = ++_calls;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.False(request.Headers.Contains("Authorization"));
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Equal(call <= 2 ? null : "bytes=2-", request.Headers.Range?.ToString());
            Assert.Equal(call switch { 1 or 3 => Asset, 2 => Cdn + "old", 4 => redirect, _ => null },
                request.RequestUri!.OriginalString);
            return Task.FromResult(call switch
            {
                1 or 3 => new HttpResponseMessage(HttpStatusCode.Found)
                    { Headers = { Location = new Uri(call == 1 ? Cdn + "old" : redirect) } },
                2 => new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StreamContent(new InterruptedStream()) { Headers = { ContentLength = Package.Length } } },
                4 => resume(),
                _ => throw new InvalidOperationException("Unexpected retry.")
            });
        }
    }

    private sealed class InterruptedStream() : MemoryStream(Package[..2])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position < Length ? base.ReadAsync(buffer, cancellationToken) :
                ValueTask.FromException<int>(new IOException(Cdn + "old"));
    }
}
