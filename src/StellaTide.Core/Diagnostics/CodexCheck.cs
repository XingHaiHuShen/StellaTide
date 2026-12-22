using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Diagnostics;

internal enum CheckStage { Locate, Start, Initialize, Quota }
internal enum CheckResult
{
    Ready, Missing, InvalidOverride, LaunchFailed, TimedOut, Disconnected,
    SignIn, Network, Throttled, Unsupported, Rejected, InvalidReply, NoGeneralQuota
}

internal sealed record QuotaCheck(CheckResult Result,
    bool FiveHours = false, bool Weekly = false, bool Other = false, bool ResetTime = false)
{
    // The Mac menu reuses the reading in memory. Never include it in report fields.
    internal UsageRateLimits? Limits { get; init; }
}

internal static class CodexCheck
{
    internal const int MaxElapsedMs = 600_000;

    internal static int Elapsed(Stopwatch watch) => (int)Math.Min(watch.ElapsedMilliseconds, MaxElapsedMs);

    internal static async Task<Version?> ReadVersionAsync(ProcessStartInfo start,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(TimeSpan.FromSeconds(4));
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
            try
            {
                process.StandardInput.Close();
                var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timer.Token);
                var buffer = new char[128];
                int length = await process.StandardOutput.ReadBlockAsync(buffer, timer.Token).ConfigureAwait(false);
                if (length == buffer.Length)
                {
                    return null;
                }
                await Task.WhenAll(drain, process.WaitForExitAsync(timer.Token)).WaitAsync(timer.Token).ConfigureAwait(false);
                const string prefix = "codex-cli ";
                var line = buffer.AsSpan(0, length).Trim();
                return process.ExitCode == 0 && line.StartsWith(prefix, StringComparison.Ordinal) &&
                    Version.TryParse(line[prefix.Length..], out var version) && version.Build >= 0 && version.Revision < 0
                    ? version : null;
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
        }
        catch (Exception error) when (error is Win32Exception or IOException or OperationCanceledException or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A custom launcher may not implement --version. The actual RPC check still matters.
            return null;
        }
    }

    internal static QuotaCheck Summarize(JsonElement data)
    {
        bool IsBucket(string key) => data.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Object;
        if (data.ValueKind != JsonValueKind.Object || (!IsBucket("rateLimits") && !IsBucket("rateLimitsByLimitId")))
        {
            return new(CheckResult.InvalidReply);
        }
        try
        {
            var parsed = CodexRateLimitsParser.Parse(data);
            // Distinguish missing limits from a partially unreadable response.
            if (parsed.Limits.Sum(limit => limit.Windows.Count) != CountDeclaredWindows(data))
            {
                return new(CheckResult.InvalidReply);
            }
            var windows = parsed.Limits.Where(limit => limit.IsGeneral).SelectMany(limit => limit.Windows).ToArray();
            if (windows.Length == 0) return new(CheckResult.NoGeneralQuota);
            return new(CheckResult.Ready,
                FiveHours: windows.Any(w => w.WindowDurationMinutes == 300),
                Weekly: windows.Any(w => w.WindowDurationMinutes >= 10_000),
                Other: windows.Any(w => w.WindowDurationMinutes is not (300 or >= 10_000)),
                ResetTime: windows.Any(w => w.ResetsAt.HasValue))
            {
                Limits = parsed
            };
        }
        catch (InvalidOperationException)
        {
            return new(CheckResult.InvalidReply);
        }
    }

    private static int CountDeclaredWindows(JsonElement data)
    {
        static int Count(JsonElement bucket)
        {
            bool Present(string key) => bucket.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null;
            return (Present("primary") ? 1 : 0) + (Present("secondary") ? 1 : 0);
        }

        // Match the shared parser's precedence. The legacy bucket can duplicate the named one.
        if (data.TryGetProperty("rateLimitsByLimitId", out var named) &&
            named.ValueKind == JsonValueKind.Object && named.EnumerateObject().Any())
        {
            return named.EnumerateObject().Sum(property => Count(property.Value));
        }
        return data.TryGetProperty("rateLimits", out var legacy) && legacy.ValueKind == JsonValueKind.Object
            ? Count(legacy) : 0;
    }

    internal static CheckResult Classify(Exception error)
    {
        if (error is OperationCanceledException or TimeoutException) return CheckResult.TimedOut;
        if (error is IOException) return CheckResult.Disconnected;
        if (error is not InvalidOperationException) return CheckResult.InvalidReply;

        // The shared client includes upstream error details. Only the category can leave here.
        var message = error.Message;
        const string prefix = "Codex app-server error ";
        if (!message.StartsWith(prefix, StringComparison.Ordinal))
        {
            return message.StartsWith("Codex app-server ", StringComparison.Ordinal)
                ? CheckResult.Disconnected : CheckResult.InvalidReply;
        }
        bool Has(string token) => message.Contains(token, StringComparison.OrdinalIgnoreCase);
        bool Code(string value) => message.StartsWith(prefix + value + ": ", StringComparison.Ordinal);
        if (Code("-32601") || Has("method not found")) return CheckResult.Unsupported;
        if (Code("401") || Has("unauthorized") || Has("not logged in") || Has("login required") ||
            Has("authentication is required") || Has("authentication required") ||
            Has("sign in") || Has("requires chatgpt")) return CheckResult.SignIn;
        if (Code("429") || Has("too many requests")) return CheckResult.Throttled;
        if (Has("error sending request") || Has("connect error") || Has("dns") ||
            Has("timed out") || Has("network")) return CheckResult.Network;
        return CheckResult.Rejected;
    }
}
