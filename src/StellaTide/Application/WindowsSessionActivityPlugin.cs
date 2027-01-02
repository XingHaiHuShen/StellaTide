using StellaTide.Application.Plugins;

namespace StellaTide.Application;

// A monitor owns its listener, recovery cursors and Codex connection. Never
// reuse them after stopping, even if the same user immediately enables it again.
internal sealed class WindowsSessionActivityPlugin(
    Func<WindowsSessionActivityPlugin.Runtime> create,
    Action<bool>? save = null,
    Func<ActivityHookChangePreview>? previewRemoval = null,
    Action<ActivityHookChangePreview>? remove = null) : ISessionActivityPlugin, IActivityHookSetupService
{
    private enum StartupState { Idle, Starting, Failed }

    private readonly Lock _gate = new();
    private Task _tail = Task.CompletedTask;
    private CancellationTokenSource? _starting;
    private volatile Runtime? _current;
    private volatile StartupState _startup;
    private int _generation;
    private volatile bool _disposed;

    public bool Enabled => _current is not null;
    internal bool Starting => _startup == StartupState.Starting;
    internal bool StartFailed => _startup == StartupState.Failed;
    internal IActivityHookSetupService Hooks => this;
    internal ICodexSessionMetadataReader? Titles => _current?.Titles;
    internal IReadOnlyList<CodexSessionActivity> Sessions => _current?.Monitor.Sessions ?? [];
    internal event Action? Changed;

    public Task SetEnabledAsync(bool enabled, bool remember = true)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Queue(enabled, remember);
        }
    }

    private Task Queue(bool enabled, bool remember)
    {
        // Publish the initial state before the host can display settings, even
        // when the worker hasn't started reading the saved reminders yet.
        _startup = enabled && _current is null ? StartupState.Starting : StartupState.Idle;
        var generation = enabled ? _generation : ++_generation;
        var cancel = enabled ? null : _starting?.CancelAsync();
        var previous = _tail;
        return _tail = Task.Run(async () =>
        {
            // A failed change is reported to its caller. A retry must still run.
            await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (cancel is not null) await cancel.ConfigureAwait(false);
            if (enabled)
            {
                if (!await StartAsync(generation).ConfigureAwait(false)) return;
            }
            else
            {
                var current = _current;
                _current = null;
                try { Changed?.Invoke(); }
                finally
                {
                    if (current is not null) await current.DisposeAsync().ConfigureAwait(false);
                }
            }
            if (remember) save?.Invoke(enabled);
        });
    }

    private async Task<bool> StartAsync(int generation)
    {
        using var startup = new CancellationTokenSource();
        lock (_gate)
        {
            if (_generation != generation) return false;
            if (_current is not null) return true;
            _starting = startup;
            _startup = StartupState.Starting;
        }

        Runtime? next = null;
        try
        {
            Changed?.Invoke();
            next = create();
            await next.Monitor.StartAsync(startup.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (_generation != generation) return false;
                _current = next;
                _startup = StartupState.Idle;
            }
            next.Subscribe(() =>
            {
                if (ReferenceEquals(_current, next)) Changed?.Invoke();
            });
            return true;
        }
        catch (OperationCanceledException) when (startup.IsCancellationRequested)
        {
            return false;
        }
        catch
        {
            lock (_gate)
            {
                if (_generation == generation) _startup = StartupState.Failed;
            }
            throw;
        }
        finally
        {
            lock (_gate) _starting = null;
            if (next is not null && !ReferenceEquals(_current, next))
                await next.DisposeAsync().ConfigureAwait(false);
            Changed?.Invoke();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                Queue(false, remember: false);
            }
            return new(_tail);
        }
    }

    Task<ActivityHookSetupStatus> IActivityHookSetupService.GetStatusAsync(CancellationToken cancellationToken) =>
        _current?.CheckHooksAsync(cancellationToken) ?? Task.FromResult(new ActivityHookSetupStatus(ActivityHookSetupState.Error));

    ActivityHookChangePreview IActivityHookSetupService.PrepareChange(ActivityHookChangeKind kind)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_current is { } current) return current.Hooks.PrepareChange(kind);
        if (kind != ActivityHookChangeKind.Uninstall) throw new InvalidOperationException();
        return previewRemoval?.Invoke() ?? new(kind, false, string.Empty);
    }

    void IActivityHookSetupService.ApplyChange(ActivityHookChangePreview preview)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_current is { } current) current.Hooks.ApplyChange(preview);
        else if (preview.Kind == ActivityHookChangeKind.Uninstall && remove is not null) remove(preview);
        else throw new InvalidOperationException();
    }

    // The settings and hover readers borrow the monitor's connection. Cancel
    // and drain both before its completion reader closes the shared transport.
    internal sealed class Runtime(CodexActivityMonitor monitor, IActivityHookSetupService hooks,
        ICodexSessionMetadataReader? titles = null) : ICodexSessionMetadataReader, IAsyncDisposable
    {
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _lifetime = new();
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;
        private bool _stopping;
        private Action<IReadOnlyList<CodexSessionActivity>>? _notify;

        internal CodexActivityMonitor Monitor { get; } = monitor;
        internal IActivityHookSetupService Hooks { get; } = hooks;
        internal ICodexSessionMetadataReader? Titles => titles is null ? null : this;

        internal void Subscribe(Action notify)
        {
            _notify = _ => notify();
            Monitor.SessionsChanged += _notify;
        }

        internal Task<ActivityHookSetupStatus> CheckHooksAsync(CancellationToken token) =>
            ReadAsync(Hooks.GetStatusAsync, token);

        Task<IReadOnlyDictionary<string, CodexSessionMetadata>> ICodexSessionMetadataReader.ReadAsync(
            IReadOnlyList<string> sessionIds, CancellationToken cancellationToken) =>
            ReadAsync(token => titles!.ReadAsync(sessionIds, token), cancellationToken);

        Task<IReadOnlyDictionary<string, CodexSessionMetadata>> ICodexSessionMetadataReader.ReadSideChatsAsync(
            IReadOnlyList<string> sessionIds, CancellationToken cancellationToken) =>
            ReadAsync(token => titles!.ReadSideChatsAsync(sessionIds, token), cancellationToken);

        private async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken token)
        {
            CancellationTokenSource linked;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_stopping, this);
                linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
                _reads++;
            }
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                var result = await read(linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                return result;
            }
            finally
            {
                linked.Dispose();
                lock (_gate)
                {
                    if (--_reads == 0 && _stopping) _drained.TrySetResult();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            Monitor.SessionsChanged -= _notify;
            _notify = null;
            lock (_gate)
            {
                _stopping = true;
                if (_reads == 0) _drained.TrySetResult();
            }
            try { await _lifetime.CancelAsync().ConfigureAwait(false); }
            finally
            {
                await _drained.Task.ConfigureAwait(false);
                _lifetime.Dispose();
                await Monitor.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
