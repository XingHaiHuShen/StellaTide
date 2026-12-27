using StellaTide.Application;
using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac;

// The updater can run two app bundles briefly. The accepted app acquires
// ownership in StartMonitoring, never while the candidate is still hidden.
internal sealed class MacResetHost(UsageMonitor monitor, Action changed, string? directory = null,
    Func<MacResetFiles, bool>? prepare = null) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private volatile MacResetController? _current;
    private MacResetController? _draining;
    private bool _updating;
    private bool _closed;
    private int _grantWarning;

    internal MacResetController? Current => _current;
    internal bool GrantWarningPending => Volatile.Read(ref _grantWarning) != 0;
    internal bool TakeGrantWarning() => Interlocked.Exchange(ref _grantWarning, 0) != 0;

    internal void Start()
    {
        lock (_gate)
        {
            if (_closed || _updating || _current is not null || MacResetFiles.TryOpen(directory) is not { } files) return;
            try
            {
                // A previous disable can outlive the process or a failed disk
                // write. Never restore old grants until the veto is discharged.
                if (prepare != null && !prepare(files))
                {
                    files.Dispose();
                    return;
                }
                _current = new(monitor, files, changed);
            }
            catch
            {
                files.Dispose();
                throw;
            }
        }
    }

    internal async Task<InstallResult> DuringUpdateAsync(Func<Action, Task<InstallResult>> install)
    {
        MacResetController? previous;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_updating) throw new InvalidOperationException("Update already in progress.");
            _updating = true;
            _draining = previous = _current;
            _current = null;
        }

        void ReleasePrevious()
        {
            if (_draining is null) return;
            if (!_draining.Release(clean: true)) Interlocked.Exchange(ref _grantWarning, 1);
            _draining = null;
        }

        void Transfer()
        {
            lock (_gate)
            {
                if (_closed) throw new OperationCanceledException();
                ReleasePrevious();
            }
        }

        bool accepted = false;
        try
        {
            if (previous is not null) await previous.StopAsync().ConfigureAwait(false);
            // Verification and system prompts can take minutes. Keep the
            // lease and disarmed grants until the candidate proves its identity.
            var result = await install(Transfer).ConfigureAwait(false);
            accepted = result.Stage == UpdateStage.Installed;
            return result;
        }
        finally
        {
            // A declined launch or rollback leaves this process responsible.
            // Demand a new reading before it can offer or schedule a reset.
            if (!accepted)
            {
                lock (_gate)
                {
                    if (!_closed) ReleasePrevious();
                    _updating = false;
                }
                if (previous is not null)
                {
                    Start();
                    if (_current is not null) _ = monitor.RefreshAfterCurrentAsync();
                }
                changed();
            }
        }
    }

    internal MacResetController? Detach()
    {
        lock (_gate)
        {
            _closed = true;
            var active = _current ?? _draining;
            _current = null;
            _draining = null;
            return active;
        }
    }

    public ValueTask DisposeAsync() => Detach()?.DisposeAsync() ?? ValueTask.CompletedTask;
}
