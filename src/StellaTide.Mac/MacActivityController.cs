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
}

// Configuration changes and listener ownership are serialized off the AppKit
// thread. A monitor can concurrently post sessions from inside its own lock.
internal sealed class MacActivityController : ISessionActivityPlugin
{
    private readonly Lock _gate = new();
    private readonly Func<string?, MacActivityRuntime> _create;
    private readonly Action<bool>? _saveEnabled;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Timer _retry;
    private readonly TimeSpan _trustRetryDelay;
    private Task _tail = Task.CompletedTask;
    private MacActivityState _state = new();
    private MacActivityRuntime? _runtime;
    private CodexActivityMonitor? _monitor;
    private string? _cli;
    private int _previewGeneration;
    private int _pending;
    private bool _disposed;

    internal MacActivityController(Func<string?, MacActivityRuntime>? create = null, Action<bool>? saveEnabled = null,
        TimeSpan? trustRetryDelay = null)
    {
        _create = create ?? MacActivityRuntime.Create;
        _saveEnabled = saveEnabled;
        _trustRetryDelay = trustRetryDelay ?? TimeSpan.FromSeconds(15);
        _retry = new Timer(_ => Retry());
    }

    internal event Action? Changed;
    internal MacActivityState State { get { lock (_gate) return _state; } }

    public bool Enabled => State.Enabled;

    public Task SetEnabledAsync(bool enabled, bool remember = true)
    {
        // Remember the user's choice before any slow trust check or shutdown.
        // The popover may be closed and the app may quit before the next render.
        if (remember) _saveEnabled?.Invoke(enabled);
        return Queue(async () =>
        {
            Publish(state => state with { Enabled = enabled, Preview = null, Issue = ActivityIssue.None });
            if (enabled) await CheckAsync().ConfigureAwait(false);
            else await StopAsync().ConfigureAwait(false);
        });
    }

    internal Task SelectExecutableAsync(string? path) => Queue(async () =>
    {
        _cli = path;
        Publish(state => new(state.Enabled, Busy: state.Busy));
        await StopAsync().ConfigureAwait(false);
        if (State.Enabled) await CheckAsync().ConfigureAwait(false);
    });

    internal Task RefreshAsync() => Queue(CheckAsync);

    internal Task PreviewAsync(ActivityHookChangeKind kind)
    {
        int generation;
        lock (_gate) generation = ++_previewGeneration;
        return Queue(() =>
        {
            var preview = Runtime.Hooks.PrepareChange(kind);
            Publish(state => generation == _previewGeneration
                ? state with { Preview = preview, Issue = ActivityIssue.None } : state);
            return Task.CompletedTask;
        }, editing: true);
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
            return Queue(async () =>
            {
                Runtime.Hooks.ApplyChange(preview);
                bool enabled = preview.Kind == ActivityHookChangeKind.Install;
                _saveEnabled?.Invoke(enabled);
                Publish(state => state with { Enabled = enabled, Preview = null });
                await StopAsync().ConfigureAwait(false);
                await CheckAsync().ConfigureAwait(false);
            }, editing: true);
        }
    }

    private MacActivityRuntime Runtime => _runtime ??= _create(_cli);

    private async Task CheckAsync()
    {
        var runtime = Runtime;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var status = await runtime.Hooks.GetStatusAsync(timeout.Token).ConfigureAwait(false);
        timeout.Token.ThrowIfCancellationRequested();
        if (!State.Enabled || status.State != ActivityHookSetupState.Active || !status.LifecycleHooksActive)
        {
            // A deliberate setup check while disabled may need hooks/list,
            // but the app-server connection must not outlive that check.
            if (!State.Enabled || _monitor != null) await StopAsync().ConfigureAwait(false);
            Publish(state => state with { Status = status, Issue = ActivityIssue.None });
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
            catch (Exception) when (!_lifetime.IsCancellationRequested)
            {
                await StopAsync().ConfigureAwait(false);
                Publish(state => state with { Status = status, Issue = ActivityIssue.Listener });
                return;
            }
        }
        Publish(state => state with
        {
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

    private void Publish(Func<MacActivityState, MacActivityState> update)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _state = update(_state);
        }
        Changed?.Invoke();
    }

    private void ScheduleRetry()
    {
        // A running monitor revalidates trust itself. Pending approval, a
        // transient CLI failure or an old app handing off its socket need a retry.
        if (!_disposed && _state is { Enabled: true, Busy: false, Preview: null } && _monitor == null)
            _retry.Change(_state.Issue == ActivityIssue.Listener ? TimeSpan.FromSeconds(3) : _trustRetryDelay,
                Timeout.InfiniteTimeSpan);
    }

    private void Retry()
    {
        lock (_gate)
        {
            if (!_disposed && _state is { Enabled: true, Busy: false, Preview: null } && _monitor == null)
                _ = RefreshAsync();
        }
    }

    private Task Queue(Func<Task> action, bool editing = false)
    {
        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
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
                    if (!editing) await StopAsync().ConfigureAwait(false);
                    Publish(state => state with
                    {
                        Preview = null, Issue = editing ? ActivityIssue.Change : ActivityIssue.Setup
                    });
                }
                finally
                {
                    Publish(state => state with { Busy = --_pending > 0 });
                    lock (_gate) ScheduleRetry();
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
