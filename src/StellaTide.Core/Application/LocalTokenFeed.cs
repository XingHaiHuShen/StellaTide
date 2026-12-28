namespace StellaTide.Application;

// Local-only sources have no account subscription. The host controls the
// enabled modules, while this feed serializes use of one incremental reader.
internal sealed class LocalTokenFeed(
    QuotaSource source, Func<ReadLocalTokens>? create, TimeProvider clock, Action changed) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private TokenModules _runningModules;
    private Task _transition = Task.CompletedTask;
    private TokenActivityMonitor? _monitor;
    private ReadLocalTokens? _readTokens;
    private TokenReadings _tokens = new(null, null, source);
    private long _generation;
    private bool _disposed;

    internal TokenReadings Current { get { lock (_gate) return _tokens; } }

    internal void RequestRefresh()
    {
        TokenActivityMonitor? monitor;
        lock (_gate) monitor = _monitor;
        monitor?.RequestRefresh();
    }

    internal void Configure(TokenModules modules)
    {
        lock (_gate)
        {
            if (!_disposed && create != null) Transition(modules);
        }
    }

    private void Transition(TokenModules next)
    {
        if (next == _runningModules) return;
        _runningModules = next;
        var generation = ++_generation;
        var previous = _monitor;
        var pending = _transition;
        _monitor = null;
        if (next == default) _readTokens = null;
        _tokens = new(next.Activity ? _tokens.Activity : null,
            next.Analysis ? _tokens.Analysis : null, source);

        // Stop outside the lock. A final reading can still be waiting to
        // enter that lock, and a replacement must never share the reader concurrently.
        _transition = Task.Run(async () =>
        {
            await pending.ConfigureAwait(false);
            if (previous != null) await previous.DisposeAsync().ConfigureAwait(false);
            lock (_gate)
            {
                if (next == default || generation != _generation) return;
                _readTokens ??= DeferredReader(create!);
                var monitor = _monitor = new TokenActivityMonitor(source, next, null, _readTokens, clock);
                monitor.Start(reading =>
                {
                    lock (_gate)
                    {
                        if (_monitor != monitor) return;
                        _tokens = reading;
                    }
                    changed();
                });
            }
        });
    }

    // Construct on the local worker, outside the lock. A temporarily
    // unavailable home directory must not fault the whole transition chain.
    private static ReadLocalTokens DeferredReader(Func<ReadLocalTokens> create)
    {
        ReadLocalTokens? read = null;
        return (first, last, activity, analysis, token) =>
            (read ??= create())(first, last, activity, analysis, token);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            Transition(default);
            return new(_transition);
        }
    }
}
