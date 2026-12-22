using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.MacCheck;

internal static class CodexProbe
{
    internal static ProcessStartInfo StartInfo(string executable, string argument)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { argument }
        };
        // An npm launcher may rely on /usr/bin/env node. Finder starts the
        // app without the interactive shell's Homebrew environment.
        var directory = Path.GetDirectoryName(executable);
        if (!string.IsNullOrEmpty(directory) && !directory.Contains(Path.PathSeparator))
        {
            start.Environment.TryGetValue("PATH", out var path);
            start.Environment["PATH"] = LauncherPath(directory, path, File.Exists, Path.PathSeparator);
        }
        return start;
    }

    internal static string LauncherPath(string directory, string? inherited, Func<string, bool> exists, char separator)
    {
        var path = string.IsNullOrEmpty(inherited) ? directory : directory + separator + inherited;
        if (separator != ':') return path;
        foreach (string fallback in new[] { "/opt/homebrew/bin", "/usr/local/bin" })
        {
            if (!path.Split(':').Contains(fallback) && exists(fallback + "/node"))
                path += ":" + fallback;
        }
        return path;
    }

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

    internal static async Task<CheckReport> QueryAsync(
        CheckReport initial, ProcessStartInfo server, TimeSpan? testTimeout = null) =>
        (await QueryUsageAsync(initial, server, CancellationToken.None, diagnostic: true, testTimeout)
            .ConfigureAwait(false)).Report;

    // Both clients use the same RPC exchange. Only the report is eligible for export.
    internal static async Task<(CheckReport Report, UsageRateLimits? Limits)> QueryUsageAsync(
        CheckReport initial, ProcessStartInfo server, CancellationToken cancellationToken,
        bool diagnostic = false, TimeSpan? testTimeout = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var report = initial with { Stage = CheckStage.Start, Result = CheckResult.LaunchFailed };
        var rpc = new JsonRpcConnection();
        var watch = Stopwatch.StartNew();
        try
        {
            rpc.Start(server);
            report = report with { Stage = CheckStage.Initialize };
            using var initTimer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            initTimer.CancelAfter(testTimeout ?? TimeSpan.FromSeconds(10));
            var request = new
            {
                clientInfo = new
                {
                    name = diagnostic ? "stellatide_diagnostic" : "stellatide",
                    title = diagnostic ? "StellaTide Mac Check" : "StellaTide",
                    version = CheckReport.VersionNumber.ToString()
                }
            };
            var hello = await rpc.RequestAsync("initialize", request, initTimer.Token).ConfigureAwait(false);
            if (hello.ValueKind != JsonValueKind.Object)
            {
                return (Timed(report, watch, CheckResult.InvalidReply), null);
            }
            await rpc.NotifyAsync("initialized", new { }, initTimer.Token).ConfigureAwait(false);
            report = report with { InitializeMs = Elapsed(watch), Stage = CheckStage.Quota };
            watch.Restart();
            using var quotaTimer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            quotaTimer.CancelAfter(testTimeout ?? TimeSpan.FromSeconds(20));
            var response = await rpc.RequestAsync("account/rateLimits/read", null, quotaTimer.Token).ConfigureAwait(false);
            return Summarize(response, report with { QuotaMs = Elapsed(watch) });
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or
            InvalidOperationException or OperationCanceledException or JsonException or ArgumentException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return (report.Stage == CheckStage.Start ? report : Timed(report, watch, Classify(error)), null);
        }
        finally
        {
            // A third-party wrapper can leave a child holding a pipe after exit.
            try
            {
                await rpc.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or Win32Exception or TimeoutException or InvalidOperationException)
            {
                // The last completed protocol stage is still useful. Never print transport errors.
            }
        }
    }

    private static int Elapsed(Stopwatch watch) => (int)Math.Min(watch.ElapsedMilliseconds, 600_000);

    private static CheckReport Timed(CheckReport r, Stopwatch watch, CheckResult result) =>
        r.Stage == CheckStage.Initialize
            ? r with { Result = result, InitializeMs = Elapsed(watch) }
            : r with { Result = result, QuotaMs = Elapsed(watch) };

    private static (CheckReport Report, UsageRateLimits? Limits) Summarize(JsonElement data, CheckReport report)
    {
        bool IsBucket(string key) => data.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Object;
        if (data.ValueKind != JsonValueKind.Object || (!IsBucket("rateLimits") && !IsBucket("rateLimitsByLimitId")))
        {
            return (report with { Result = CheckResult.InvalidReply }, null);
        }
        try
        {
            var parsed = CodexRateLimitsParser.Parse(data);
            // Distinguish missing limits from a partially unreadable response.
            if (parsed.Limits.Sum(limit => limit.Windows.Count) != CountDeclaredWindows(data))
            {
                return (report with { Result = CheckResult.InvalidReply }, null);
            }
            var windows = parsed.Limits.Where(limit => limit.IsGeneral).SelectMany(limit => limit.Windows).ToArray();
            return (report with
            {
                Result = windows.Length > 0 ? CheckResult.Ready : CheckResult.NoGeneralQuota,
                FiveHours = windows.Any(w => w.WindowDurationMinutes == 300),
                Weekly = windows.Any(w => w.WindowDurationMinutes >= 10_000),
                Other = windows.Any(w => w.WindowDurationMinutes is not (300 or >= 10_000)),
                ResetTime = windows.Any(w => w.ResetsAt.HasValue)
            }, windows.Length > 0 ? parsed : null);
        }
        catch (InvalidOperationException)
        {
            return (report with { Result = CheckResult.InvalidReply }, null);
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

    private static CheckResult Classify(Exception error)
    {
        if (error is OperationCanceledException) return CheckResult.TimedOut;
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
