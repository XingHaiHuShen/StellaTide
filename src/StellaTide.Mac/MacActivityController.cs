using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Infrastructure.Codex;
using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac;

internal enum ActivityIssue { None, Setup, Listener, Change }

internal sealed record MacActivityState(
    bool Enabled = false, ActivityHookSetupStatus? Status = null, bool Busy = false,
    ActivityHookChangePreview? Preview = null, ActivityIssue Issue = ActivityIssue.None)
{
    internal IReadOnlyList<CodexSessionActivity> Sessions { get; init; } = [];
    internal ICodexSessionMetadataReader? Titles { get; init; }
    internal ActivityHookChangeKind? PendingCheck { get; init; }
    internal bool SocketPathTooLong { get; init; }
}

// Configuration changes and listener ownership are serialized off the AppKit
// thread. A monitor can concurrently post sessions from inside its own lock.
internal sealed class MacActivityController : ISessionActivityPlugin
{
    private readonly Lock _gate = new();
    private readonly Func<string?, MacActivityRuntime> _create;
    private readonly Action<bool>? _saveEnabled;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ITimer _retry;
    private int _listenerRetrySeconds;
    private Task _tail = Task.CompletedTask;
    private MacActivityState _state = new();
    private MacActivityRuntime? _runtime;
    private CodexActivityMonitor? _monitor;
    private string? _cli;
    private (bool? Found, string? Path) _requested;
    private bool _switching;
    private int _previewGeneration;
    private int _pending;
    private bool _disposed;

    internal MacActivityController(Func<string?, MacActivityRuntime>? create = null, Action<bool>? saveEnabled = null,
        TimeProvider? retryClock = null, bool awaitDiscovery = false)
    {
        _create = create ?? MacActivityRuntime.Create;
        _saveEnabled = saveEnabled;
        _requested = (awaitDiscovery ? null : true, null);
        _retry = (retryClock ?? TimeProvider.System).CreateTimer(_ => Retry(), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal event Action? Changed;
    internal MacActivityState State
    {
        get { lock (_gate) return _switching && !_disposed ? new(_state.Enabled, Busy: true) : _state; }
    }

    public bool Enabled => State.Enabled;

    public Task SetEnabledAsync(bool enabled, bool remember = true)
    {
        // Remember the user's choice before any slow trust check or shutdown.
        // The popover may be closed and the app may quit before the next render.
        if (remember) _saveEnabled?.Invoke(enabled);
        return Queue(async () =>
        {
            _listenerRetrySeconds = 0;
            Publish(state => state with
            {
                Enabled = enabled, Preview = null, Issue = ActivityIssue.None, SocketPathTooLong = false
            });
            if (enabled) await CheckAsync().ConfigureAwait(false);
            else await StopAsync().ConfigureAwait(false);
        });
    }

    internal Task SelectExecutableAsync(Func<(bool? Found, string? Path)> executable)
    {
        lock (_gate)
        {
            // Notifications can arrive out of order. Hide the old reader and
            // coalesce changes while its monitor and connection drain.
            if (_disposed) return Task.CompletedTask;
            var latest = executable();
            if (latest == _requested) return _tail;
            _requested = latest;
            if (_switching) return _tail;
            _switching = true;
            return Queue(async () =>
            {
                _listenerRetrySeconds = 0;
                Publish(state => new(state.Enabled, Busy: state.Busy));
                try { await StopAsync().ConfigureAwait(false); }
                finally
                {
                    lock (_gate)
                    {
                        _cli = _requested.Found == true ? _requested.Path : null;
                        _switching = false;
                    }
                }
                if (State.Enabled) await CheckAsync().ConfigureAwait(false);
            });
        }
    }

    internal Task RefreshAsync() => Queue(CheckAsync);

    internal Task PreviewAsync(ActivityHookChangeKind kind)
    {
        int generation;
        lock (_gate) generation = ++_previewGeneration;
        return QueueEdit(() =>
        {
            var preview = Runtime.Hooks.PrepareChange(kind);
            Publish(state => generation == _previewGeneration ? state with { Preview = preview } : state);
        });
    }

    internal void CancelPreview()
    {
        lock (_gate)
        {
            _previewGeneration++;
            // Ordinary popover closes should not postpone the next trust check.
            // The generation still cancels any preview being prepared.
            if (_state.Preview is null) return;
            _state = _state with { Preview = null };
            ScheduleRetry();
        }
    }

    internal Task ApplyAsync(ActivityHookChangePreview preview)
    {
        lock (_gate)
        {
            // Accept only the displayed preview. Closing the popover after
            // clicking confirm must not discard that already accepted edit.
            if (_state.Busy || !ReferenceEquals(_state.Preview, preview) || !preview.HasChanges)
                return Task.CompletedTask;
            return QueueEdit(() => Runtime.Hooks.ApplyChange(preview), async () =>
            {
                // The reviewed file has already been replaced. A failed follow-up
                // check cannot undo the write or restore the old trust result.
                bool enabled = preview.Kind == ActivityHookChangeKind.Install;
                var status = new ActivityHookSetupStatus(enabled ? ActivityHookSetupState.InstalledStatusUnavailable
                    : ActivityHookSetupState.NotInstalled, HasInstalledHandlers: enabled);
                _listenerRetrySeconds = 0;
                Publish(state => new(enabled, status, Busy: state.Busy) { PendingCheck = preview.Kind });
                _saveEnabled?.Invoke(enabled);
                await StopAsync().ConfigureAwait(false);
                await CheckAsync().ConfigureAwait(false);
            });
        }
    }

    private MacActivityRuntime Runtime => _runtime ??= _create(_cli);
    // Local hook configuration can still be checked when the CLI is missing.
    private bool CanCheck { get { lock (_gate) return _requested.Found.HasValue && !_switching; } }

    private async Task CheckAsync()
    {
        if (!CanCheck) return;
        var runtime = Runtime;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var status = await runtime.Hooks.GetStatusAsync(timeout.Token).ConfigureAwait(false);
        timeout.Token.ThrowIfCancellationRequested();
        if (!CanCheck) return;
        if (!State.Enabled || status.State != ActivityHookSetupState.Active || !status.LifecycleHooksActive)
        {
            // A deliberate setup check while disabled may need hooks/list,
            // but the app-server connection must not outlive that check.
            if (!State.Enabled || _monitor != null) await StopAsync().ConfigureAwait(false);
            _listenerRetrySeconds = 0;
            // A read failure gives no new evidence about the last write. A
            // removal preview will read both files afresh before it can proceed.
            bool unreadable = status is { State: ActivityHookSetupState.Error, Detail: null };
            Publish(state => state with
            {
                Status = unreadable && state.Status?.HasInstalledHandlers == true
                    ? status with { HasInstalledHandlers = true } : status,
                PendingCheck = unreadable ? state.PendingCheck : null,
                Issue = ActivityIssue.None, SocketPathTooLong = false
            });
            return;
        }

        if (_monitor == null)
        {
            try
            {
                var monitor = runtime.CreateMonitor(status => AccessLost(runtime, status));
                lock (_gate) _monitor = monitor;
                monitor.SessionsChanged += sessions => Publish(state =>
                    _monitor == monitor ? state with { Sessions = sessions } : state);
                await monitor.StartAsync(_lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (!_lifetime.IsCancellationRequested)
            {
                await StopAsync().ConfigureAwait(false);
                // Another instance may briefly own the socket during update handoff.
                _listenerRetrySeconds = _listenerRetrySeconds == 0 ? 3 : Math.Min(60, _listenerRetrySeconds * 2);
                Publish(state => state with
                {
                    Status = status, Issue = ActivityIssue.Listener, PendingCheck = null,
                    SocketPathTooLong = error is PathTooLongException
                });
                return;
            }
        }
        _listenerRetrySeconds = 0;
        Publish(state => state with
        {
            PendingCheck = null, SocketPathTooLong = false,
            Status = status, Issue = ActivityIssue.None, Titles = state.Titles ?? new CodexSessionMetadataReader(runtime.Session)
        });
    }

    private void AccessLost(MacActivityRuntime owner, ActivityHookSetupStatus status)
    {
        // Called by the recovery loop. Awaiting Stop here would join that same loop.
        _ = Queue(async () =>
        {
            if (!ReferenceEquals(_runtime, owner) || _monitor == null) return;
            await StopAsync().ConfigureAwait(false);
            Publish(state => state with { Status = status, Issue = ActivityIssue.None, Preview = null });
        });
    }

    private async Task StopAsync()
    {
        var monitor = _monitor;
        lock (_gate) _monitor = null;
        Publish(state => state with { Sessions = [], Titles = null });
        var runtime = _runtime;
        _runtime = null;
        try
        {
            if (monitor != null) await monitor.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (runtime != null) await runtime.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void Publish(Func<MacActivityState, MacActivityState> update, bool scheduleRetry = false)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _state = update(_state);
            if (scheduleRetry) ScheduleRetry();
        }
        Changed?.Invoke();
    }

    private bool CanRetry => !_disposed && _monitor == null &&
        _state is { Enabled: true, Busy: false, Preview: null, SocketPathTooLong: false };

    private void ScheduleRetry()
    {
        // A running monitor revalidates trust itself. A path that exceeds
        // Darwin's limit needs a manual check after the environment changes.
        if (CanRetry)
            _retry.Change(TimeSpan.FromSeconds(_listenerRetrySeconds == 0 ? 15 : _listenerRetrySeconds),
                Timeout.InfiniteTimeSpan);
    }

    private void Retry()
    {
        lock (_gate)
        {
            if (CanRetry) _ = RefreshAsync();
        }
    }

    private Task QueueEdit(Action edit, Func<Task>? verify = null) => Queue(() =>
    {
        try { edit(); }
        catch (Exception)
        {
            Publish(state => state with { Preview = null, Issue = ActivityIssue.Change });
            return Task.CompletedTask;
        }
        return verify?.Invoke() ?? Task.CompletedTask;
    });

    private Task Queue(Func<Task> action)
    {
        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            _retry.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _pending++;
            _state = _state with { Busy = true };
            var previous = _tail;
            _tail = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                if (_lifetime.IsCancellationRequested) return;
                try
                {
                    await action().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    await StopAsync().ConfigureAwait(false);
                    _listenerRetrySeconds = 0;
                    Publish(state => state with
                    {
                        Preview = null, Issue = ActivityIssue.Setup,
                        Status = state.Status?.State == ActivityHookSetupState.Active
                            ? new(ActivityHookSetupState.InstalledStatusUnavailable, HasInstalledHandlers: true) : state.Status
                    });
                }
                finally
                {
                    Publish(state => state with { Busy = --_pending > 0 }, scheduleRetry: true);
                }
            });
            return _tail;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task tail;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _state = new();
            tail = _tail;
        }
        await _retry.DisposeAsync().ConfigureAwait(false);
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await tail.ConfigureAwait(false);
        await StopAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
