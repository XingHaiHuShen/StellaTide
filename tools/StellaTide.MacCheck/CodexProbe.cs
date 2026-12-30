using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using StellaTide.Diagnostics;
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

    internal static async Task<CheckReport> QueryAsync(
        CheckReport initial, ProcessStartInfo server, TimeSpan? testTimeout = null) =>
        (await QueryUsageAsync(initial, server, CancellationToken.None, diagnostic: true, testTimeout)
            .ConfigureAwait(false)).Report;

    // Both clients use the same RPC exchange. Only the report is eligible for export.
    internal static async Task<(CheckReport Report, UsageRateLimits? Limits, string? UnavailableOwner)> QueryUsageAsync(
        CheckReport initial, ProcessStartInfo server, CancellationToken cancellationToken,
        bool diagnostic = false, TimeSpan? testTimeout = null, Action? accountChanged = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rpc = new JsonRpcConnection();
        try
        {
            return await ReadQuotaAsync(rpc, initial, server, cancellationToken, diagnostic, testTimeout, accountChanged)
                .ConfigureAwait(false);
        }
        finally
        {
            await CloseAsync(rpc).ConfigureAwait(false);
        }
    }

    // The owner supplies the connection and determines how long to keep it alive.
    // Both the standalone check and normal quota reads always close it above.
    internal static async Task<(CheckReport Report, UsageRateLimits? Limits, string? UnavailableOwner)> ReadQuotaAsync(
        JsonRpcConnection rpc, CheckReport initial, ProcessStartInfo server, CancellationToken cancellationToken,
        bool diagnostic = false, TimeSpan? testTimeout = null, Action? accountChanged = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var report = initial with { Stage = CheckStage.Start, Result = CheckResult.LaunchFailed };
        var watch = Stopwatch.StartNew();
        // Only ordinary menu reads handle a switch in place. Reset sessions
        // have their own listener, which invalidates the entire preflight.
        var revisions = 0;
        var scope = new Lock();
        void OnNotification(object? sender, string method)
        {
            if (method != "account/updated") return;
            lock (scope)
            {
                if (accountChanged is null || cancellationToken.IsCancellationRequested) return;
                if (++revisions == 1) accountChanged();
            }
        }
        if (accountChanged is not null) rpc.NotificationReceived += OnNotification;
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
                    version = report.ToolVersion.ToString()
                }
            };
            var hello = await rpc.RequestAsync("initialize", request, initTimer.Token).ConfigureAwait(false);
            if (hello.ValueKind != JsonValueKind.Object)
            {
                return (Timed(report, watch, CheckResult.InvalidReply), null, null);
            }
            await rpc.NotifyAsync("initialized", new { }, initTimer.Token).ConfigureAwait(false);
            report = report with { InitializeMs = CodexCheck.Elapsed(watch), Stage = CheckStage.Quota };
            watch.Restart();
            using var quotaTimer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            quotaTimer.CancelAfter(testTimeout ?? TimeSpan.FromSeconds(20));
            for (var attempt = 0; ; attempt++)
            {
                // A handshake notice precedes the first read. If the switch
                // crossed the read itself, recheck once on this same process
                // within the original deadline, never by starting a new probe.
                int before;
                lock (scope) before = revisions;
                var response = await rpc.RequestAsync("account/rateLimits/read", null, quotaTimer.Token).ConfigureAwait(false);
                var elapsed = CodexCheck.Elapsed(watch);
                var quota = CodexCheck.Summarize(response, keepPartialReading: !diagnostic);
                var owner = !diagnostic && quota.Limits is null ? CodexRateLimitsParser.ReadAccountKey(response) : null;
                lock (scope)
                {
                    // The read loop can deliver a switch while we are parsing
                    // the preceding reply. Retire the callback only after parsing.
                    if (before == revisions)
                    {
                        accountChanged = null;
                        return (report with
                        {
                            QuotaMs = elapsed, Result = quota.Result, FiveHours = quota.FiveHours,
                            Weekly = quota.Weekly, Other = quota.Other, ResetTime = quota.ResetTime
                        }, quota.Limits, owner);
                    }
                    if (attempt > 0) return (Timed(report, watch, CheckResult.InvalidReply), null, null);
                }
            }
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or
            InvalidOperationException or OperationCanceledException or JsonException or ArgumentException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return (report.Stage == CheckStage.Start ? report : Timed(report, watch, CodexCheck.Classify(error)), null, null);
        }
        finally
        {
            lock (scope) accountChanged = null;
            rpc.NotificationReceived -= OnNotification;
        }
    }

    internal static async Task CloseAsync(JsonRpcConnection rpc)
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

    private static CheckReport Timed(CheckReport r, Stopwatch watch, CheckResult result) =>
        r.Stage == CheckStage.Initialize
            ? r with { Result = result, InitializeMs = CodexCheck.Elapsed(watch) }
            : r with { Result = result, QuotaMs = CodexCheck.Elapsed(watch) };
}
