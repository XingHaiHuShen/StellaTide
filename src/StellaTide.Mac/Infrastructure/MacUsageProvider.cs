using System.ComponentModel;
using System.Diagnostics;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;
using StellaTide.MacCheck;

namespace StellaTide.Mac.Infrastructure;

internal sealed class MacUsageProvider(
    Func<string?, CliLocation> locate,
    Func<string, string, ProcessStartInfo> start) : IUsageProvider, IResetSessionProvider
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _selection = new();
    private string? _selectedPath;
    private CliLocation? _resolvedLocation;
    private bool _retryVersion;
    private long _accountRevision;
    private object? _lastPreflight;
    private (CliLocation? Location, CheckReport? Report, string? AccountKey, bool HasReading) _last;

    internal MacUsageProvider() : this(CliLocator.Find, CodexProbe.StartInfo) { }

    public event EventHandler? RateLimitsChanged;
    public event EventHandler<string>? DiagnosticMessage;

    internal event Action? ExecutableChanged;
    // Null means discovery is pending. A missing manual CLI must retire its
    // old connection but retain the chosen path instead of falling back.
    internal (bool? Found, string? Path) ActivityExecutable
    {
        get
        {
            lock (_gate)
                return (_resolvedLocation is null ? null : _resolvedLocation.Executable != null,
                    _resolvedLocation?.Executable ?? _selectedPath);
        }
    }

    internal CheckReport? LastReport { get { lock (_gate) return _last.Report; } }
    internal CliLocation? LastLocation { get { lock (_gate) return _last.Location; } }

    public IResetSession CreateResetSession()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_selection is null, this);
            var selection = _selection.Token;
            var path = _selectedPath;
            var revision = _accountRevision;
            var notificationRevision = revision;
            var ticket = new object();
            bool IsCurrent(string key)
            {
                lock (_gate) return _selection?.Token == selection && _accountRevision == revision &&
                    _last.AccountKey == key && ReferenceEquals(_lastPreflight, ticket);
            }
            void AccountUpdated()
            {
                lock (_gate)
                {
                    // A notification invalidates the original confirmation even if
                    // the replacement quota read names the very same account.
                    // If a second switch arrives during the replacement read,
                    // invalidate that read too. Never advance the write's revision.
                    if (_selection?.Token != selection || _accountRevision != notificationRevision) return;
                    notificationRevision = ++_accountRevision;
                    _last = default;
                }
                RateLimitsChanged?.Invoke(this, new UsageAccountChangedEventArgs());
            }
            return new MacResetSession((rpc, token) => ReadAsync(path, revision, rpc, selection, token, ticket),
                IsCurrent, AccountUpdated, selection);
        }
    }

    internal IAccountTokenSource CreateAccountTokenSource()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_selection is null, this);
            // A partial reading can identify an account even though the strict
            // diagnostic records an invalid reply.
            if (_last.Report is not null && !_last.HasReading)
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
        CancellationTokenSource? previous = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_selection is null, this);
            if (_selectedPath == absolutePath)
            {
                if (_last.Report is not { CliVersion: null }) return;
                _retryVersion = true;
            }
            else
            {
                previous = _selection;
                _selection = new();
                _selectedPath = absolutePath;
                _resolvedLocation = null;
                _retryVersion = false;
                _last = default;
            }
        }

        if (previous is null)
        {
            // An explicit retry of an unknown version keeps the same account.
            RateLimitsChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        // Invalidate the monitor's account before cancelling a superseded read.
        // The event can immediately queue a new read, so invoke it outside the lock.
        try
        {
            ExecutableChanged?.Invoke();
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
            var revision = _accountRevision;
            // UsageMonitor serializes reads. Keep discovery and Process.Start off AppKit's thread.
            return Task.Run(() => ReadAsync(path, revision, null, selection, cancellationToken), cancellationToken);
        }
    }

    private async Task<UsageSnapshot> ReadAsync(string? path, long revision, JsonRpcConnection? preflight,
        CancellationToken selection, CancellationToken cancellationToken, object? ticket = null)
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
        // Automatic discovery can switch executables without a preference change.
        // Retire the old reading before a slow or unsuccessful probe can reuse it.
        bool changed;
        bool discovered;
        CheckReport? cached;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_selection?.Token != selection) throw new OperationCanceledException(selection);
            if (revision != _accountRevision) throw new ResetAccountChangedException();
            discovered = _resolvedLocation is null || _resolvedLocation.Executable != location.Executable;
            _resolvedLocation = location;
            changed = _last.Location?.Executable is { } previous && previous != location.Executable;
            if (changed)
            {
                revision = ++_accountRevision;
                _last = default;
            }
            cached = !_retryVersion && _last.Location?.Executable == location.Executable ? _last.Report : null;
            _retryVersion = false;
        }
        if (discovered) ExecutableChanged?.Invoke();
        if (changed)
        {
            var change = new UsageAccountChangedEventArgs();
            RateLimitsChanged?.Invoke(this, change);
            if (preflight is not null) throw new ResetAccountChangedException();
            // When a monitor owns the read it already queued the new generation.
            if (change.RefreshQueued) throw new InvalidOperationException("Quota.ExecutableChanged");
        }
        var report = CheckReport.For(location, Program.VersionNumber);
        UsageRateLimits? limits = null;
        string? unavailableOwner = null;
        void InvalidateForCurrentRead()
        {
            lock (_gate)
            {
                if (_selection?.Token != selection || revision != _accountRevision) return;
                revision = ++_accountRevision;
                _lastPreflight = null;
                _last = default;
            }
            RateLimitsChanged?.Invoke(this, new UsageAccountChangedEventArgs { RefreshInProgress = true });
        }
        if (location.Executable is { } executable)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var version = cached is null
                    ? await CodexCheck.ReadVersionAsync(start(executable, "--version"), token).ConfigureAwait(false)
                    : cached.CliVersion;
                report = report with { CliVersion = version };
                token.ThrowIfCancellationRequested();
                var server = start(executable, "app-server");
                (report, limits, unavailableOwner) = preflight is null
                    ? await CodexProbe.QueryUsageAsync(report, server, token, accountChanged: InvalidateForCurrentRead)
                        .ConfigureAwait(false)
                    : await CodexProbe.ReadQuotaAsync(preflight, report, server, token).ConfigureAwait(false);
            }
            catch (Exception error) when (IsLauncherError(error))
            {
                // Process construction can include the user's full executable path in its error.
                report = report with { Stage = CheckStage.Start, Result = CheckResult.LaunchFailed };
            }
        }

        var snapshot = limits is null ? null : CreateSnapshot(limits, DateTimeOffset.UtcNow);
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_selection?.Token != selection) throw new OperationCanceledException(selection);
            if (revision != _accountRevision) throw new ResetAccountChangedException();
            if (_last.AccountKey is { } previous && previous != limits?.AccountKey) _accountRevision++;
            _last = (location, report, limits?.AccountKey, snapshot is not null);
            // Even a same-account read can supersede a card before the write.
            _lastPreflight = ticket is not null && snapshot is not null &&
                ResetCreditSelection.HasGeneralWindow(snapshot.ResetLimits, snapshot.FetchedAt) ? ticket : null;
        }

        if (snapshot is null)
        {
            var code = $"{report.Stage}.{report.Result}";
            DiagnosticMessage?.Invoke(this, code);
            if (report.Result == CheckResult.SignIn) throw new UsageSignInRequiredException(code);
            if (unavailableOwner is not null) throw new UsageQuotaUnavailableException(code, unavailableOwner);
            if (report.Result is CheckResult.TimedOut or CheckResult.Network or CheckResult.Disconnected)
            {
                throw new IOException(code);
            }
            throw new InvalidOperationException(code);
        }
        return snapshot;
    }

    private static UsageSnapshot CreateSnapshot(UsageRateLimits limits, DateTimeOffset fetchedAt)
    {
        // The menu and read-only details share one response and observation time.
        // Keep the underlying buckets free of billing data and redeemable cards.
        var general = limits.Limits.Where(bucket => bucket.IsGeneral)
            .Select(bucket => new UsageLimitBucket("codex", "Codex", true, bucket.Windows, null, null, null, null))
            .ToArray();
        return new UsageSnapshot(limits with { Limits = general, ResetCredits = null }, fetchedAt)
        {
            ReadOnlyDetails = CreditDetails.From(limits, fetchedAt),
            ResetSource = ResetCreditSelection.For(limits, general, fetchedAt)
        };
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
            _resolvedLocation = null;
            _last = default;
        }
        if (selection is not null)
        {
            await selection.CancelAsync().ConfigureAwait(false);
            selection.Dispose();
        }
    }
}
