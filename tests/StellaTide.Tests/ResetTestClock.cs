namespace StellaTide.Tests;

// Only the one-shot deadline moves. Synthetic CLI timeouts use the real clock.
internal sealed class ResetTestClock(DateTimeOffset? start = null) : TimeProvider, ITimer
{
    private DateTimeOffset _now = start ?? DateTimeOffset.UnixEpoch;
    private TimerCallback? _callback;
    public DateTimeOffset? Due { get; private set; }
    public override DateTimeOffset GetUtcNow() => _now;
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        _callback = callback;
        Change(dueTime, period);
        return this;
    }

    public bool Change(TimeSpan dueTime, TimeSpan period)
    {
        Due = dueTime == Timeout.InfiniteTimeSpan ? null : _now + dueTime;
        return true;
    }

    public void Advance(int seconds)
    {
        JumpWithoutFiring(seconds);
        if (Due <= _now)
        {
            Due = null;
            FireQueuedCallback();
        }
    }

    public void JumpWithoutFiring(int seconds) => _now = _now.AddSeconds(seconds);

    public void FireQueuedCallback() => _callback!(null);
    public void Dispose() => Due = null;
    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
}
