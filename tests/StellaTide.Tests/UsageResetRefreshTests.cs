using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Tests;

public sealed class UsageResetRefreshTests
{
    [Fact]
    public async Task CoincidentDeadlinesReadOnceAndStaleWindowsHaveBoundedFollowUps()
    {
        var clock = new Clock();
        var reset = clock.GetUtcNow().AddSeconds(30);
        var source = new Source(clock) { Deadlines = [reset, reset, null] };
        await using var monitor = new UsageMonitor(source, clock: clock);
        await monitor.StartAsync();
        clock.Advance(29);
        Assert.Equal(1, source.Reads);
        clock.Advance(1);
        Assert.Equal(2, source.Reads);
        clock.Advance(5);
        Assert.Equal(3, source.Reads);
        clock.Advance(15);
        Assert.Equal(4, source.Reads);
        Assert.Null(clock.Due);
        await monitor.RefreshAsync();
        clock.Advance(60);
        Assert.Equal(5, source.Reads);
        Assert.Null(clock.Due);
    }

    [Fact]
    public async Task UpdatedWindowCancelsOldRetriesAndKeepsTheNextDistinctDeadline()
    {
        var clock = new Clock();
        var first = clock.GetUtcNow().AddSeconds(30);
        var second = first.AddSeconds(11);
        var source = new Source(clock) { Deadlines = [second, first] };
        await using var monitor = new UsageMonitor(source, clock: clock);
        await monitor.StartAsync();
        source.Deadlines = [first.AddHours(5), second];
        clock.Advance(30);
        Assert.Equal(second, clock.Due);
        clock.Advance(5);
        Assert.Equal(2, source.Reads);
        source.Deadlines = [first.AddHours(5), second.AddDays(7)];
        clock.Advance(6);
        Assert.Equal(3, source.Reads);
        Assert.Equal(first.AddHours(5), clock.Due);
        source.Deadlines = [null];
        source.Notify();
        Assert.Null(clock.Due);
        clock.FireQueuedCallback();
        Assert.Equal(4, source.Reads);
    }

    [Fact]
    public async Task FailedReadPreservesPendingChecksAndShutdownCancelsTheTimer()
    {
        var clock = new Clock();
        var reset = clock.GetUtcNow().AddSeconds(3);
        var source = new Source(clock) { Deadlines = [reset] };
        await using var monitor = new UsageMonitor(source, clock: clock);
        await monitor.StartAsync();
        source.Fail = true;
        clock.Advance(3);
        Assert.Equal(reset.AddSeconds(5), clock.Due);
        source.Fail = false;
        clock.Advance(5);
        Assert.Equal(3, source.Reads);
        await monitor.DisposeAsync();
        Assert.Null(clock.Due);
        clock.FireQueuedCallback();
        Assert.Equal(3, source.Reads);
    }

    [Fact]
    public async Task AReadThatStraddlesResetRechecksImmediatelyWithoutOverlapping()
    {
        var clock = new Clock();
        var reset = clock.GetUtcNow().AddSeconds(10);
        var source = new Source(clock) { Deadlines = [reset] };
        await using var monitor = new UsageMonitor(source, clock: clock);
        await monitor.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.WaitFor = release.Task;
        var pending = monitor.RefreshAsync();
        clock.Advance(11);
        Assert.Equal(2, source.Reads);
        release.SetResult();
        await pending;
        Assert.Equal(clock.GetUtcNow().AddMilliseconds(1), clock.Due);
        source.Deadlines = [reset.AddHours(5)];
        clock.Advance(1);
        Assert.Equal(3, source.Reads);
        Assert.Equal(reset.AddHours(5), clock.Due);
    }

    private sealed class Source(Clock clock) : IUsageProvider
    {
        public DateTimeOffset?[] Deadlines { get; set; } = [];
        public int Reads { get; private set; }
        public bool Fail { get; set; }
        public Task WaitFor { get; set; } = Task.CompletedTask;
        public event EventHandler? RateLimitsChanged;
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }
        public void Notify() => RateLimitsChanged?.Invoke(this, EventArgs.Empty);
        public async Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            await WaitFor.WaitAsync(cancellationToken);
            if (Fail) throw new InvalidOperationException("Unavailable");
            var windows = Deadlines.Select(time => new UsageWindow("Limit", 60, 300, time)).ToArray();
            var bucket = new UsageLimitBucket("codex", "Codex", true, windows, null, null, null, null);
            return new UsageSnapshot(new UsageRateLimits([bucket], null, null), clock.GetUtcNow());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal sealed class Clock : TimeProvider, ITimer
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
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
}
