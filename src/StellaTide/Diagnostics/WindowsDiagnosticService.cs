using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text.Json;
using StellaTide.Infrastructure;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Codex.Hooks;

namespace StellaTide.Diagnostics;

internal sealed class WindowsDiagnosticService(
    Func<string> locate, Func<CodexHookConfigurationPlan> inspectHooks, bool customCli, TimeSpan? testTimeout = null,
    Func<string, bool>? otherCommand = null, Func<DisplayPreferenceFiles>? preferences = null)
{
    internal WindowsDiagnosticService() : this(CodexExecutableLocator.Resolve,
        static () => new CodexHookConfigurationManager().PlanInstall(), HasVariable(CodexExecutableLocator.OverrideVariable),
        otherCommand: static selected => CodexExecutableLocator.HasOtherCommand(
            selected, CodexExecutableLocator.NpmCommand, Environment.GetEnvironmentVariable("PATH")),
        preferences: static () => InspectPreferences([
            AppPaths.LanguagePreferenceFile, AppPaths.ThemePreferenceFile, AppPaths.AccentPaletteFile,
            AppPaths.DisplayModeFile, AppPaths.WidgetDensityFile, AppPaths.ScrollBarPreferenceFile,
            AppPaths.DetailedViewSectionsFile, AppPaths.DisplayedLimitPreferenceFile, AppPaths.TimeFormatPreferenceFile]))
    {
    }

    // The OS can block on a network path. Stop waiting for read-only inspection
    // immediately on close. Only the awaiting caller may start a child process.
    private Task<(WindowsDiagnosticReport Report, string? Command)> InspectAsync(CancellationToken cancellationToken) =>
        Task.Run(() => Inspect(cancellationToken), cancellationToken).WaitAsync(cancellationToken);

    internal async Task<WindowsDiagnosticReport> CheckLocalAsync(CancellationToken cancellationToken) =>
        (await InspectAsync(cancellationToken).ConfigureAwait(false)).Report;

    // Only the explicit connection check may start the CLI. Keep the process and
    // its notifications separate from the widget's normal session and log.
    internal async Task<WindowsDiagnosticReport> CheckConnectionAsync(CancellationToken cancellationToken)
    {
        var (report, command) = await InspectAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!report.CanConnect || command is null) return report;
        return await Task.Run(() => ProbeAsync(report, command, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private (WindowsDiagnosticReport Report, string? Command) Inspect(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? command = null;
        WindowsCliSource source;
        try
        {
            command = Path.GetFullPath(locate());
            source = IsUnder(command, CodexExecutableLocator.ManagedBin) ? WindowsCliSource.Managed :
                customCli ? WindowsCliSource.Override :
                command.Equals(CodexExecutableLocator.NpmCommand, StringComparison.OrdinalIgnoreCase)
                    ? WindowsCliSource.Npm : WindowsCliSource.Path;
        }
        catch (FileNotFoundException)
        {
            source = customCli ? WindowsCliSource.InvalidOverride : WindowsCliSource.Missing;
        }
        catch (Exception error) when (IsCheckFailure(error))
        {
            source = customCli && error is ArgumentException or NotSupportedException
                ? WindowsCliSource.InvalidOverride : WindowsCliSource.Unavailable;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var report = new WindowsDiagnosticReport(source, HasVariable("CODEX_HOME"), customCli,
            InspectSafely(ProxySource, WindowsProxySource.Unavailable),
            InspectSafely(Installation, WindowsInstallKind.Unavailable),
            Directory.Exists(AppPaths.LocalDataDirectory),
            InspectSafely(HookStatus, HookConfiguration.Unavailable),
            command is not null && otherCommand is not null && InspectSafely(() => otherCommand(command), false),
            preferences is null ? DisplayPreferenceFiles.NoFiles : InspectSafely(preferences, DisplayPreferenceFiles.Unavailable));
        cancellationToken.ThrowIfCancellationRequested();
        return (report, command);
    }

    internal static DisplayPreferenceFiles InspectPreferences(IEnumerable<string> files)
    {
        var result = DisplayPreferenceFiles.NoFiles;
        foreach (var path in files)
        {
            try
            {
                // Check access only. Absent preferences use the built-in defaults.
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                result = DisplayPreferenceFiles.Readable;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception error) when (IsCheckFailure(error)) { return DisplayPreferenceFiles.Unavailable; }
        }
        return result;
    }

    private static T InspectSafely<T>(Func<T> inspect, T unavailable)
    {
        try { return inspect(); }
        catch (Exception error) when (IsCheckFailure(error)) { return unavailable; }
    }

    private static bool HasVariable(string name) => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name));

    private static bool IsUnder(string path, string directory) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static WindowsInstallKind Installation()
    {
        if (Environment.ProcessPath is not { } path) return WindowsInstallKind.Unavailable;
        if (IsUnder(path, Path.Combine(AppPaths.LocalDataDirectory, "app"))) return WindowsInstallKind.Managed;
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return IsUnder(path, Path.GetTempPath()) || IsUnder(path, Path.Combine(appData, "Temp"))
            ? WindowsInstallKind.Temporary : WindowsInstallKind.Portable;
    }

    private static WindowsProxySource ProxySource() =>
        CodexProcessStartInfoFactory.HasEnvironmentProxy ? WindowsProxySource.Environment :
        CodexProcessStartInfoFactory.HasSystemProxy ? WindowsProxySource.System : WindowsProxySource.None;

    private HookConfiguration HookStatus() => inspectHooks() switch
    {
        { ErrorKind: CodexHookConfigurationErrorKind.HooksDisabled } => HookConfiguration.Disabled,
        { Error: not null } => HookConfiguration.Unavailable,
        { HasChanges: false } => HookConfiguration.Configured,
        { HasRecognizedHandlers: true } => HookConfiguration.UpdateRequired,
        _ => HookConfiguration.Missing
    };

    private async Task<WindowsDiagnosticReport> ProbeAsync(WindowsDiagnosticReport report, string command,
        CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        await using var session = new CodexAppServerSession();
        JsonRpcConnection rpc;
        try
        {
            var version = CodexProcessStartInfoFactory.CreateVersionCommand(command);
            report = report with { CliVersion = await CodexCheck.ReadVersionAsync(version, cancellationToken).ConfigureAwait(false) };
            watch.Restart();
            var (start, fallback) = CodexProcessStartInfoFactory.Resolve(command, autoDetected: !customCli);
            // The native executable and its optional npm fallback each get a 10s handshake.
            using var timer = Deadline(TimeSpan.FromSeconds(22), cancellationToken);
            rpc = await session.StartConnectionAsync(start, fallback, diagnostic: true, timer.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (IsCheckFailure(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = error is Win32Exception or UnauthorizedAccessException or SecurityException or ArgumentException
                ? CheckResult.LaunchFailed : CodexCheck.Classify(error);
            return report with { Initialize = result, InitializeMs = CodexCheck.Elapsed(watch) };
        }
        try
        {
            report = report with { Initialize = CheckResult.Ready, InitializeMs = CodexCheck.Elapsed(watch) };
            report = await QueryQuotaAsync(report, rpc, cancellationToken).ConfigureAwait(false);
            if (report.Hooks == HookConfiguration.Configured)
            {
                report = await QueryTrustAsync(report, rpc, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await CodexAppServerSession.DisposeDiagnosticConnectionAsync(rpc).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return report;
    }

    private async Task<WindowsDiagnosticReport> QueryQuotaAsync(WindowsDiagnosticReport report,
        JsonRpcConnection rpc, CancellationToken cancellationToken)
    {
        using var timer = Deadline(TimeSpan.FromSeconds(20), cancellationToken);
        var watch = Stopwatch.StartNew();
        try
        {
            var data = await rpc.RequestAsync("account/rateLimits/read", null, timer.Token).ConfigureAwait(false);
            var quota = CodexCheck.Summarize(data);
            return report with
            {
                Quota = quota.Result, QuotaMs = CodexCheck.Elapsed(watch), FiveHours = quota.FiveHours,
                Weekly = quota.Weekly, Other = quota.Other, ResetTime = quota.ResetTime
            };
        }
        catch (Exception error) when (IsCheckFailure(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return report with { Quota = CodexCheck.Classify(error), QuotaMs = CodexCheck.Elapsed(watch) };
        }
    }

    private async Task<WindowsDiagnosticReport> QueryTrustAsync(WindowsDiagnosticReport report,
        JsonRpcConnection rpc, CancellationToken cancellationToken)
    {
        using var timer = Deadline(TimeSpan.FromSeconds(5), cancellationToken);
        var watch = Stopwatch.StartNew();
        try
        {
            var query = new { cwds = new[] { Environment.CurrentDirectory } };
            var data = await rpc.RequestAsync("hooks/list", query, timer.Token).ConfigureAwait(false);
            var evaluation = CodexHookTrustStatusParser.ParseLifecycle(data);
            if (evaluation == CodexHookTrustEvaluation.Active)
            {
                evaluation = CodexHookTrustStatusParser.ParsePermission(data);
            }
            var trust = evaluation switch
            {
                CodexHookTrustEvaluation.Active => HookTrust.Trusted,
                CodexHookTrustEvaluation.ApprovalRequired => HookTrust.Pending,
                CodexHookTrustEvaluation.Modified => HookTrust.Modified,
                _ => HookTrust.Unavailable
            };
            return report with { HookQuery = CheckResult.Ready, HookTrust = trust, HooksMs = CodexCheck.Elapsed(watch) };
        }
        catch (Exception error) when (IsCheckFailure(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return report with
            {
                HookQuery = CodexCheck.Classify(error), HookTrust = HookTrust.Unavailable, HooksMs = CodexCheck.Elapsed(watch)
            };
        }
    }

    private CancellationTokenSource Deadline(TimeSpan duration, CancellationToken cancellationToken)
    {
        var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(testTimeout ?? duration);
        return timer;
    }

    private static bool IsCheckFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        SecurityException or Win32Exception or ArgumentException or JsonException or InvalidOperationException or
        NotSupportedException or OperationCanceledException or TimeoutException;
}
