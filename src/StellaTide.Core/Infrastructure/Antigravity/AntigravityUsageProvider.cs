using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using System.Text;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Antigravity;

internal sealed class AntigravityUsageProvider(
    Func<string?, CancellationToken, AntigravityExecutable> locate, string? explicitPath)
{
    private string? _signedInPath;

    internal Func<ProcessStartInfo, CancellationToken, Task<(int ExitCode, byte[] Output, byte[] Error)>> Run
        { get; init; } = AntigravityProcess.RunAsync;
    internal TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(20);

    // Signature verification and process startup can both block the calling thread.
    internal Task<AntigravityQuota> ReadAsync(CancellationToken cancellationToken) =>
        Task.Run(() => ReadCoreAsync(cancellationToken), cancellationToken);

    private async Task<AntigravityQuota> ReadCoreAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ReadTimeout);
        var token = deadline.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            using var tool = locate(explicitPath, token);
            if (!Path.IsPathFullyQualified(tool.Path)) throw new SecurityException();
            if (tool.Path != _signedInPath) await CheckLoginAsync(tool, token).ConfigureAwait(false);

            var (code, output, error) = await ExecuteAsync(tool, status: false, token).ConfigureAwait(false);
            if (code != 0)
            {
                // A failed quota command alone cannot establish a signed-out account.
                await CheckLoginAsync(tool, token).ConfigureAwait(false);
                throw new AntigravityException(Classify(output, error));
            }
            var quota = AntigravityQuotaParser.Parse(output);
            token.ThrowIfCancellationRequested();
            return quota.HasBuckets ? quota : throw new AntigravityException(AntigravityError.Unavailable);
        }
        catch (Exception ex) when (ex is not AntigravityException)
        {
            _signedInPath = null;
            cancellationToken.ThrowIfCancellationRequested();
            // Never attach a CLI message, selected path or parser exception to the result.
            throw new AntigravityException(ex switch
            {
                OperationCanceledException or TimeoutException => AntigravityError.Timeout,
                FileNotFoundException or DirectoryNotFoundException or Win32Exception { NativeErrorCode: 2 or 3 }
                    => AntigravityError.NotFound,
                SecurityException or UnauthorizedAccessException => AntigravityError.Untrusted,
                JsonException => AntigravityError.Unsupported,
                _ => AntigravityError.Failed
            });
        }
    }

    private async Task CheckLoginAsync(AntigravityExecutable tool, CancellationToken token)
    {
        _signedInPath = null;
        var (code, output, error) = await ExecuteAsync(tool, status: true, token).ConfigureAwait(false);
        if (code != 0)
        {
            var reason = Classify(output, error);
            // Older CLIs may reject --status itself with exit code 1.
            if (code == 1 && reason == AntigravityError.Failed) reason = AntigravityError.SignedOut;
            throw new AntigravityException(reason);
        }
        _signedInPath = tool.Path;
    }

    private async Task<(int ExitCode, byte[] Output, byte[] Error)> ExecuteAsync(
        AntigravityExecutable tool, bool status, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory = Directory.CreateTempSubdirectory("StellaTide-agy-");
        try
        {
            var start = AntigravityProcess.StartInfo(tool.Path, directory.FullName, status);
            tool.Verify();
            token.ThrowIfCancellationRequested();
            var result = await Run(start, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            try { directory.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static AntigravityError Classify(byte[] output, byte[] error)
    {
        string message = Encoding.UTF8.GetString(error) + "\n" + Encoding.UTF8.GetString(output);
        bool Has(string text) => message.Contains(text, StringComparison.OrdinalIgnoreCase);
        const string throttled = "HTTP 429";
        int index = message.IndexOf(throttled, StringComparison.OrdinalIgnoreCase);
        bool http429 = index >= 0 && (index + throttled.Length == message.Length ||
            !char.IsAsciiDigit(message[index + throttled.Length]));
        if (http429 || Has("too many requests") || Has("rate limit exceeded") || Has("RESOURCE_EXHAUSTED"))
            return AntigravityError.RateLimited;
        if (Has("unknown command") || Has("unknown flag") || Has("flag provided but not defined"))
            return AntigravityError.Unsupported;
        if (Has("timed out") || Has("deadline exceeded")) return AntigravityError.Timeout;
        return AntigravityError.Failed;
    }
}
