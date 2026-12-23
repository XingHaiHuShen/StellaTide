using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using StellaTide.Application.Updates;

namespace StellaTide.Infrastructure.Updates;

internal static class UpdatePackageDownloader
{
    internal const long MaximumPackageBytes = 256L * 1024 * 1024;

    // The source establishes the package URI and its permitted CDN. Redirects are manual
    // so every request is checked before a download can leave the source's trust boundary.
    internal static async Task DownloadAsync(
        HttpClient client, UpdateRelease release, string destinationPath, IProgress<long>? bytesReceived,
        Func<Uri, bool> allowRedirect, CancellationToken cancellationToken, Action<string, string, CancellationToken>? commit = null,
        bool retryOnce = false, Action<long>? onRetry = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsHttps(release.DownloadUri) || release.Size is <= 0 or > MaximumPackageBytes ||
            release.Sha256.Length != SHA256.HashSizeInBytes * 2 || !release.Sha256.All(char.IsAsciiHexDigit))
        {
            throw new InvalidDataException("Invalid update package details.");
        }

        var target = Path.GetFullPath(destinationPath);
        var folder = Path.GetDirectoryName(target);
        if (folder is null || File.Exists(target) || Directory.Exists(target) ||
            File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException("The target must be a new file in a staging directory.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var temporary = Path.Combine(folder, $".{Guid.NewGuid():N}.part");
        var owned = false;
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                BufferSize = 64 * 1024, Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var output = new FileStream(temporary, options))
            {
                owned = true;
                await ReceiveVerifiedAsync(client, release, output, bytesReceived, allowRedirect, retryOnce, onRetry,
                    timeout.Token).ConfigureAwait(false);
            }

            timeout.Token.ThrowIfCancellationRequested();
            // macOS records Internet provenance before making the verified file visible.
            if (commit is null) File.Move(temporary, target);
            else commit(temporary, target, timeout.Token);
            owned = false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Update download timed out.");
        }
        catch (HttpRequestException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Signed asset URLs may contain short-lived credentials.
            throw new HttpRequestException("Update download failed.", null, ex.StatusCode);
        }
        finally
        {
            if (owned) File.Delete(temporary);
        }
    }

    private static async Task ReceiveVerifiedAsync(HttpClient client, UpdateRelease release, FileStream output,
        IProgress<long>? bytesReceived, Func<Uri, bool> allowRedirect, bool retryOnce, Action<long>? onRetry,
        CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var canRetry = retryOnce;
        while (true)
        {
            // Only resume the open file from this click. Obtain a fresh signed URL on every attempt.
            var offset = output.Position;
            try
            {
                using var initial = await GetAsync(client, release.DownloadUri, offset, token)
                    .ConfigureAwait(false);
                using var redirected = await FollowRedirectAsync(client, initial, allowRedirect, offset, token)
                    .ConfigureAwait(false);
                var response = redirected ?? initial;
                if (response.Headers.Contains("Retry-After")) canRetry = false;
                response.EnsureSuccessStatusCode();
                ValidateResponse(response, offset, release.Size);
                if (offset != 0 && response.StatusCode == HttpStatusCode.OK)
                {
                    // This server ignored Range. Replace the partial bytes and restart the whole-file hash.
                    output.SetLength(0);
                    output.Position = 0;
                    hash.GetHashAndReset();
                }
                await CopyAsync(response.Content, output, release.Size, hash, bytesReceived, token)
                    .ConfigureAwait(false);
                // A response without Content-Length may finish early without a transport exception.
                if (retryOnce && output.Position < release.Size)
                    throw new HttpRequestException("Incomplete update download.");
                break;
            }
            catch (Exception ex) when (canRetry && !token.IsCancellationRequested &&
                output.Position < release.Size && IsTransient(ex))
            {
                canRetry = false;
                onRetry?.Invoke(output.Position);
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }

        if (output.Position != release.Size ||
            !hash.GetHashAndReset().AsSpan().SequenceEqual(Convert.FromHexString(release.Sha256)))
        {
            throw new InvalidDataException("Update package verification failed.");
        }
    }

    private static bool IsTransient(Exception error) => error is
        OperationCanceledException or TimeoutException or
        HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError or
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout } or
        HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.Unknown or
            HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded };

    private static bool IsHttps(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    private static async Task<HttpResponseMessage> GetAsync(
        HttpClient client, Uri url, long offset, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (offset > 0) request.Headers.Range = new(offset, null);
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
        catch (IOException)
        {
            throw new HttpRequestException("Could not read the update response.");
        }
    }

    private static async Task<HttpResponseMessage?> FollowRedirectAsync(
        HttpClient client, HttpResponseMessage initial, Func<Uri, bool> allowRedirect, long offset, CancellationToken token)
    {
        if (initial.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
            HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
        {
            return null;
        }
        if (initial.Headers.Location is not { } location || !IsHttps(location) || !allowRedirect(location))
        {
            throw new InvalidDataException("Untrusted update redirect.");
        }

        return await GetAsync(client, location, offset, token).ConfigureAwait(false);
    }

    private static void ValidateResponse(HttpResponseMessage response, long offset, long size)
    {
        var headers = response.Content.Headers;
        var expected = response.StatusCode == HttpStatusCode.PartialContent ? size - offset : size;
        // The typed getter can synthesize a length for buffered content even after an invalid header.
        if (headers.NonValidated.TryGetValues("Content-Length", out var lengths) &&
            (lengths.Count != 1 || !long.TryParse(lengths.ToString(), NumberStyles.None, CultureInfo.InvariantCulture,
                out var length) || length != expected))
            throw new InvalidDataException("Invalid update package length.");

        if (response.StatusCode == HttpStatusCode.OK && !headers.Contains("Content-Range")) return;

        if (response.StatusCode == HttpStatusCode.PartialContent && offset > 0 &&
            headers.NonValidated.TryGetValues("Content-Range", out var ranges) && ranges.Count == 1 &&
            headers.ContentRange is { } range && range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) &&
            range.From == offset && range.To == size - 1 && range.Length == size) return;

        throw new InvalidDataException("Unexpected update package response.");
    }

    private static async Task CopyAsync(HttpContent content, FileStream output, long size, IncrementalHash hash,
        IProgress<long>? bytesReceived, CancellationToken token)
    {
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var buffer = new byte[64 * 1024];
        long nextProgressAt = 0;
        // The HTTP response owns its stream. Disk writes and quarantine errors must stay distinguishable
        // from a network reset, which can surface as a plain IOException during a read.
        Stream? input = null;
        while (true)
        {
            int count;
            try
            {
                stalled.CancelAfter(TimeSpan.FromSeconds(45));
                input ??= await content.ReadAsStreamAsync(stalled.Token).ConfigureAwait(false);
                count = await input.ReadAsync(buffer, stalled.Token).ConfigureAwait(false);
            }
            catch (IOException)
            {
                throw new HttpRequestException("Update download ended unexpectedly.");
            }
            if (count == 0) return;
            if (output.Position + count > size)
                throw new InvalidDataException("Update package exceeded its declared size.");

            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            hash.AppendData(buffer, 0, count);
            // Avoid queuing one UI callback for every network read.
            var now = Environment.TickCount64;
            if (now >= nextProgressAt || output.Position == size)
            {
                bytesReceived?.Report(output.Position);
                nextProgressAt = now + 100;
            }
        }
    }
}
