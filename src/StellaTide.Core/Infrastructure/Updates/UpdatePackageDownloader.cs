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
        Func<Uri, bool> allowRedirect, CancellationToken cancellationToken, Action<string, string, CancellationToken>? commit = null)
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
        try
        {
            using var initial = await client.GetAsync(release.DownloadUri, HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            using var redirected = await FollowRedirectAsync(client, initial, allowRedirect, timeout.Token)
                .ConfigureAwait(false);
            var response = redirected ?? initial;
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentLength is { } length && length != release.Size)
            {
                throw new InvalidDataException("Unexpected update package response.");
            }

            await SaveVerifiedAsync(response.Content, release, target, folder, bytesReceived, commit, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Update download timed out.");
        }
        catch (HttpRequestException ex)
        {
            // Signed asset URLs may contain short-lived credentials.
            throw new HttpRequestException("Update download failed.", null, ex.StatusCode);
        }
        catch (HttpIOException)
        {
            throw new HttpRequestException("Update download ended unexpectedly.");
        }
    }

    private static bool IsHttps(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    private static async Task<HttpResponseMessage?> FollowRedirectAsync(
        HttpClient client, HttpResponseMessage initial, Func<Uri, bool> allowRedirect, CancellationToken cancellationToken)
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

        return await client.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task SaveVerifiedAsync(
        HttpContent content, UpdateRelease release, string target, string folder, IProgress<long>? bytesReceived,
        Action<string, string, CancellationToken>? commit, CancellationToken cancellationToken)
    {
        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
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
                var buffer = new byte[64 * 1024];
                long received = 0;
                long nextProgressAt = 0;
                using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                while (true)
                {
                    stalled.CancelAfter(TimeSpan.FromSeconds(45));
                    var count = await input.ReadAsync(buffer, stalled.Token).ConfigureAwait(false);
                    if (count == 0)
                    {
                        break;
                    }
                    received += count;
                    if (received > release.Size)
                    {
                        throw new InvalidDataException("Update package exceeded its declared size.");
                    }
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    // Avoid queuing one UI callback for every network read.
                    var now = Environment.TickCount64;
                    if (now >= nextProgressAt || received == release.Size)
                    {
                        bytesReceived?.Report(received);
                        nextProgressAt = now + 100;
                    }
                }

                if (received != release.Size ||
                    !hash.GetHashAndReset().AsSpan().SequenceEqual(Convert.FromHexString(release.Sha256)))
                {
                    throw new InvalidDataException("Update package verification failed.");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            // macOS records Internet provenance before making the verified file visible.
            if (commit is null) File.Move(temporary, target);
            else commit(temporary, target, cancellationToken);
            owned = false;
        }
        finally
        {
            if (owned)
            {
                File.Delete(temporary);
            }
        }
    }
}
