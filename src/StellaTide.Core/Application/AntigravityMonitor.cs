using StellaTide.Domain;

namespace StellaTide.Application;

// One provider per enabled path. A retired process must drain before its
// replacement starts, even if it ignores cancellation while being shut down.
internal sealed class AntigravityMonitor : IAsyncDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private readonly Lock _gate = new();
    private readonly Func<string?, Func<CancellationToken, Task<AntigravityQuota>>> _create;
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly LocalTokenFeed _tokens;
    private TokenModules _modules;
    private SourcePreferences _sources = SourcePreferences.NewInstall;
    private Func<CancellationToken, Task<AntigravityQuota>>? _read;
    private AntigravityReading _current = new();
    private CancellationTokenSource? _active;
    private Task _tail = Task.CompletedTask;
    private DateTimeOffset _lastAttempt;
    private DateTimeOffset _next;
    private int _failures;
    private bool _disposed;

    internal AntigravityMonitor(
        Func<string?, Func<CancellationToken, Task<AntigravityQuota>>> create,
        TimeProvider? clock = null,
        Func<ReadLocalTokens>? createTokens = null)
    {
        _create = create;
        _clock = clock ?? TimeProvider.System;
        _tokens = new(QuotaSource.Antigravity, createTokens, _clock, () => Changed?.Invoke());
        _timer = _clock.CreateTimer(_ => RefreshCore(force: false, background: true),
            null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal event Action? Changed;
    internal AntigravityReading Current { get { lock (_gate) return _current; } }
    internal TokenReadings Tokens => _tokens.Current;

    internal void SetTokenModules(TokenModules modules)
    {
        lock (_gate)
        {
            if (_disposed || modules == _modules) return;
            _modules = modules;
            ApplyTokenModules();
        }
        Changed?.Invoke();
    }

    // Changing a CLI path, pin or login does not invalidate desktop history.
    private void ApplyTokenModules() =>
        _tokens.Configure(_sources.SetupComplete && _sources.AntigravityEnabled ? _modules : default);

    internal void Configure(SourcePreferences preferences)
    {
        bool notify;
        lock (_gate)
        {
            if (_disposed) return;
            var replace = preferences.AntigravityEnabled != _sources.AntigravityEnabled ||
                preferences.AgyPath != _sources.AgyPath;
            _sources = preferences;
            ApplyTokenModules();
            if (replace)
            {
                Retire();
                _read = preferences.AntigravityEnabled ? _create(preferences.AgyPath) : null;
                _current = new();
                _failures = 0;
                _next = default;
            }

            notify = (_read != null && (replace || Pinned) && StartIfDue(false)) || replace;
            Schedule();
        }
        if (notify) Changed?.Invoke();
    }

    internal void Refresh(bool force = true)
    {
        if (force) _tokens.RequestRefresh();
        RefreshCore(force, background: false);
    }

    // Wake and wall-clock corrections can both make an existing reading stale.
    // An unpinned, hidden tab must not start a new process for either event.
    internal void RecheckClock(bool viewing) => RefreshCore(force: false, background: !viewing);

    private bool Pinned => _sources.Pinned == QuotaSource.Antigravity;

    private void RefreshCore(bool force, bool background)
    {
        bool started;
        lock (_gate)
        {
            if (_disposed || _read == null || (background && !Pinned)) return;
            started = StartIfDue(force);
            Schedule();
        }
        if (started) Changed?.Invoke();
    }

    private bool StartIfDue(bool force)
    {
        if (_read == null || _active != null) return false;
        var now = _clock.GetUtcNow();
        // Clock corrections must not extend a successful reading or an error
        // backoff beyond its normal lifetime.
        if (!force && now >= _lastAttempt && now < _next) return false;

        var read = _read;
        var prior = _tail;
        var request = _active = new CancellationTokenSource();
        _current = _current with { Refreshing = true };
        _tail = Task.Run(async () =>
        {
            await prior.ConfigureAwait(false);
            await ReadAsync(read, request).ConfigureAwait(false);
        });
        return true;
    }

    private async Task ReadAsync(Func<CancellationToken, Task<AntigravityQuota>> read, CancellationTokenSource request)
    {
        var started = _clock.GetUtcNow();
        AntigravityReading result;
        try
        {
            request.Token.ThrowIfCancellationRequested();
            var quota = await read(request.Token).ConfigureAwait(false);
            result = quota.HasBuckets
                ? new(quota, _clock.GetUtcNow())
                : new(Error: AntigravityError.Unavailable);
        }
        catch (Exception error)
        {
            result = new(Error: error switch
            {
                AntigravityException known => known.Error,
                OperationCanceledException or TimeoutException => AntigravityError.Timeout,
                _ => AntigravityError.Failed
            });
        }

        lock (_gate)
        {
            if (_active != request) return;
            request.Dispose();
            _active = null;
            _current = result;
            var now = _clock.GetUtcNow();
            _lastAttempt = now;
            if (result.Quota is { } quota)
            {
                _failures = 0;
                _next = now + Interval;
                foreach (var bucket in quota.Gemini.Concat(quota.ThirdParty))
                {
                    if (!bucket.Available || bucket.ResetsAt is not { } reset || reset <= started) continue;
                    // A manual refresh may straddle the very reset that its
                    // in-flight request coalesced. Recheck once, without
                    // continuously polling a server repeating an old reset.
                    var due = reset <= now ? (Pinned ? now.AddSeconds(2) : now) : reset;
                    if (due < _next) _next = due;
                }
            }
            else
            {
                // Retain neither an uncertain account's quota nor CLI error text.
                _failures = Math.Min(4, _failures + 1);
                _next = now + Interval * (1 << (_failures - 1));
            }
            Schedule();
        }
        Changed?.Invoke();
    }

    private void Schedule()
    {
        var delay = _next - _clock.GetUtcNow();
        _timer.Change(_read != null && Pinned && _active == null
            ? TimeSpan.FromMilliseconds(Math.Clamp(delay.TotalMilliseconds, 1, Interval.TotalMilliseconds * 8))
            : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void Retire()
    {
        if (_active == null) return;
        _tail = CancelAndDrainAsync(_active, _tail);
        _active = null;
    }

    private static async Task CancelAndDrainAsync(CancellationTokenSource request, Task worker)
    {
        using (request)
            await Task.WhenAll(request.CancelAsync(), worker).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                _timer.Dispose();
                Retire();
                _read = null;
                _current = new();
                Changed = null;
            }
            return new(Task.WhenAll(_tail, _tokens.DisposeAsync().AsTask()));
        }
    }
}
