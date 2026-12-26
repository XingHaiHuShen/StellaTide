using System.ComponentModel;
using System.Diagnostics;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.MacCheck;

namespace StellaTide.Mac.Infrastructure;

internal sealed class MacUsageProvider(
    Func<string?, CliLocation> locate,
    Func<string, string, ProcessStartInfo> start) : IUsageProvider
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _selection = new();
    private string? _selectedPath;
    private (CliLocation? Location, CheckReport? Report, string? AccountKey) _last;

    internal MacUsageProvider() : this(CliLocator.Find, CodexProbe.StartInfo) { }

    public event EventHandler? RateLimitsChanged;
    public event EventHandler<string>? DiagnosticMessage;

    internal CheckReport? LastReport { get { lock (_gate) return _last.Report; } }
    internal CliLocation? LastLocation { get { lock (_gate) return _last.Location; } }

    internal IAccountTokenSource CreateAccountTokenSource()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_selection is null, this);
            if (_last.Report is { Result: not CheckResult.Ready })
                throw new InvalidOperationException("TokenActivity.QuotaUnavailable");
            var selection = _selection.Token;
            var path = _selectedPath;
            // Reuse the exact executable that supplied the quota. Discovery
            // order can change between two independent app-server launches.
            var location = _last.Location;
            var accountKey = _last.AccountKey;
            // A switch changes the selection before it notifies the monitor and cancels old reads.
            bool IsCurrent()
            {
                lock (_gate) return _selection?.Token == selection && _last.AccountKey == accountKey &&
                    _last.Location?.Executable == location?.Executable;
            }
            return new MacAccountTokenSource(() => location ?? locate(path), start, IsCurrent, accountKey, selection);
        }
    }

    internal void SelectExecutable(string? absolutePath)
    {
        CancellationTokenSource previous;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_selection is null, this);
            if (_selectedPath == absolutePath) return;
            previous = _selection;
            _selection = new();
            _selectedPath = absolutePath;
            _last = default;
        }

        // Invalidate the monitor's account before cancelling a superseded read.
        // The event can immediately queue a new read, so invoke it outside the lock.
        try
        {
            RateLimitsChanged?.Invoke(this, new UsageAccountChangedEventArgs());
        }
        finally
        {
            previous.Cancel();
            previous.Dispose();
        }
    }

    public Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_selection is null, this);
            var selection = _selection.Token;
            var path = _selectedPath;
            // UsageMonitor serializes reads. Keep discovery and Process.Start off AppKit's thread.
            return Task.Run(() => ReadAsync(path, selection, cancellationToken), cancellationToken);
        }
    }

    private async Task<UsageSnapshot> ReadAsync(string? path, CancellationToken selection,
        CancellationToken cancellationToken)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(selection, cancellationToken);
        var token = request.Token;
        token.ThrowIfCancellationRequested();
        CliLocation location;
        try
        {
            location = locate(path);
        }
        catch (Exception error) when (IsLauncherError(error))
        {
            location = new(path is null ? CliSource.Missing : CliSource.Override, null, false, false);
        }
        var report = CheckReport.For(location, Program.VersionNumber);
        UsageRateLimits? limits = null;
        if (location.Executable is { } executable)
        {
            CheckReport? cached;
            lock (_gate)
            {
                cached = _last.Location?.Executable == executable ? _last.Report : null;
            }
            try
            {
                token.ThrowIfCancellationRequested();
                var version = cached is null
                    ? await CodexCheck.ReadVersionAsync(start(executable, "--version"), token).ConfigureAwait(false)
                    : cached.CliVersion;
                report = report with { CliVersion = version };
                token.ThrowIfCancellationRequested();
                (report, limits) = await CodexProbe.QueryUsageAsync(report, start(executable, "app-server"), token)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (IsLauncherError(error))
            {
                // Process construction can include the user's full executable path in its error.
                report = report with { Stage = CheckStage.Start, Result = CheckResult.LaunchFailed };
            }
        }

        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_selection?.Token != selection) throw new OperationCanceledException(selection);
            _last = (location, report, limits?.AccountKey);
        }

        if (limits is null)
        {
            var code = $"{report.Stage}.{report.Result}";
            DiagnosticMessage?.Invoke(this, code);
            if (report.Result is CheckResult.TimedOut or CheckResult.Network or CheckResult.Disconnected)
            {
                throw new IOException(code);
            }
            throw new InvalidOperationException(code);
        }

        // This prototype displays general windows only. Do not keep any card or billing data.
        var general = limits.Limits.Where(bucket => bucket.IsGeneral)
            .Select(bucket => new UsageLimitBucket("codex", "Codex", true, bucket.Windows, null, null, null, null))
            .ToArray();
        return new UsageSnapshot(limits with { Limits = general, ResetCredits = null }, DateTimeOffset.UtcNow);
    }

    private static bool IsLauncherError(Exception error) =>
        error is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException
            or Win32Exception or NotSupportedException or DllNotFoundException or EntryPointNotFoundException;

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? selection;
        lock (_gate)
        {
            selection = _selection;
            _selection = null;
            _selectedPath = null;
            _last = default;
        }
        if (selection is not null)
        {
            await selection.CancelAsync().ConfigureAwait(false);
            selection.Dispose();
        }
    }
}
