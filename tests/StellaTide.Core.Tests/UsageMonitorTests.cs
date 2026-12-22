using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Tests;

public sealed class UsageMonitorTests
{
    [Fact]
    public async Task TimeoutRetriesOnceAndCanRecoverWithoutReportingOffline()
    {
        var provider = new TimeoutOnceProvider();
        await using var monitor = new UsageMonitor(provider, requestTimeout: TimeSpan.FromMilliseconds(30));
        var updated = 0;
        var failed = 0;
        monitor.SnapshotUpdated += _ => updated++;
        monitor.RefreshFailed += _ => failed++;
        await monitor.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, provider.ReadCount);
        Assert.Equal(1, updated);
        Assert.Equal(0, failed);
    }

    private const string QuotaTransportError =
        "Codex app-server error -32603: failed to fetch codex rate limits: error sending request for url";

    [Theory]
    [InlineData(QuotaTransportError, 3)]
    [InlineData("Codex app-server error -32603: error sending request for another method", 2)]
    public async Task OnlyQuotaTransportFailureGetsASecondRetry(string secondError, int expectedReads)
    {
        var provider = new FailingTwiceProvider(secondError);
        await using var monitor = new UsageMonitor(provider);
        var updated = 0;
        var failed = 0;
        monitor.SnapshotUpdated += _ => updated++;
        monitor.RefreshFailed += _ => failed++;

        await monitor.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(expectedReads, provider.ReadCount);
        Assert.Equal(expectedReads == 3 ? 1 : 0, updated);
        Assert.Equal(expectedReads == 2 ? 1 : 0, failed);
    }

    private sealed class FailingTwiceProvider(string secondError) : IUsageProvider
    {
        public int ReadCount { get; private set; }
        public event EventHandler? RateLimitsChanged { add { } remove { } }
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }

        public Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default)
        {
            return ++ReadCount switch
            {
                1 => Task.FromException<UsageSnapshot>(new InvalidOperationException(QuotaTransportError)),
                2 => Task.FromException<UsageSnapshot>(new InvalidOperationException(secondError)),
                _ => Task.FromResult(new UsageSnapshot(
                    new UsageRateLimits([], PlanType: null, ResetCredits: null),
                    FetchedAt: DateTimeOffset.Now))
            };
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TimeoutOnceProvider : IUsageProvider
    {
        public int ReadCount { get; private set; }
        public event EventHandler? RateLimitsChanged { add { } remove { } }
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }
        public async Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default)
        {
            if (++ReadCount == 1) { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            return new UsageSnapshot(new UsageRateLimits([], null, null), DateTimeOffset.Now);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheLastAccountChangeCanPublishAndFailureKeepsTheAccountPending(bool failOldRead)
    {
        var provider = new SwitchingProvider();
        await using var monitor = new UsageMonitor(provider);
        var snapshots = new List<string?>();
        var failed = 0;
        var newReadFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.SnapshotUpdated += snapshot => snapshots.Add(snapshot.RateLimits.AccountKey);
        monitor.RefreshFailed += _ =>
        {
            failed++;
            if (provider.ReadCount == 3)
            {
                newReadFailed.TrySetResult();
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await monitor.StartAsync(timeout.Token);
        var original = monitor.AccountGeneration;
        var oldRead = monitor.RefreshAsync(timeout.Token);
        provider.NotifyAccountChange();
        var first = monitor.AccountGeneration;
        Assert.NotSame(original, first);
        Assert.True(monitor.IsAccountPending);
        Assert.Null(monitor.AccountKey);
        provider.NotifyAccountChange();
        var last = monitor.AccountGeneration;
        Assert.NotSame(first, last);
        Assert.False(provider.OldReadToken.IsCancellationRequested);

        if (failOldRead)
        {
            provider.Delayed.SetException(new InvalidOperationException("obsolete read"));
        }
        else
        {
            provider.Delayed.SetResult(SwitchingProvider.Snapshot("old"));
        }
        await oldRead.WaitAsync(timeout.Token);
        await newReadFailed.Task.WaitAsync(timeout.Token);
        Assert.Equal(1, failed);
        Assert.Same(last, monitor.AccountGeneration);
        Assert.True(monitor.IsAccountPending);
        Assert.Null(monitor.AccountKey);
        Assert.Equal(["old"], snapshots);

        await monitor.RefreshAfterCurrentAsync(timeout.Token);
        Assert.Equal(4, provider.ReadCount);
        Assert.Equal(["old", "new"], snapshots);
        Assert.NotSame(last, monitor.AccountGeneration);
        Assert.False(monitor.IsAccountPending);
        Assert.Equal("new", monitor.AccountKey);
    }

    private sealed class SwitchingProvider : IUsageProvider
    {
        public int ReadCount { get; private set; }
        public TaskCompletionSource<UsageSnapshot> Delayed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken OldReadToken { get; private set; }
        public event EventHandler? RateLimitsChanged;
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }
        public void NotifyAccountChange() => RateLimitsChanged?.Invoke(this, new UsageAccountChangedEventArgs());
        public static UsageSnapshot Snapshot(string key) =>
            new(new UsageRateLimits([], null, null) { AccountKey = key }, DateTimeOffset.UtcNow);
        public Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default)
        {
            if (++ReadCount == 2)
            {
                OldReadToken = cancellationToken;
                return Delayed.Task.WaitAsync(cancellationToken);
            }
            return ReadCount == 3
                ? Task.FromException<UsageSnapshot>(new InvalidOperationException("new account unavailable"))
                : Task.FromResult(Snapshot(ReadCount == 1 ? "old" : "new"));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task RefreshAfterCurrentWaitsAndReadsFreshUsage()
    {
        var provider = new BlockingUsageProvider();
        await using var monitor = new UsageMonitor(provider);

        var activeRefresh = monitor.RefreshAsync();
        await provider.FirstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var refreshAfterCurrent = monitor.RefreshAfterCurrentAsync();
        Assert.False(refreshAfterCurrent.IsCompleted);

        provider.ReleaseFirstRead.TrySetResult();
        await Task.WhenAll(activeRefresh, refreshAfterCurrent)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, provider.ReadCount);
    }

    [Fact]
    public async Task CancellingQueuedRefreshDoesNotInterruptActiveReadOrQueueOrdinaryRefresh()
    {
        var provider = new BlockingUsageProvider();
        await using var monitor = new UsageMonitor(provider);
        using var caller = new CancellationTokenSource();
        var active = monitor.RefreshAsync();
        await provider.FirstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var queued = monitor.RefreshAfterCurrentAsync(caller.Token);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => queued.WaitAsync(TimeSpan.FromSeconds(5)));
        await monitor.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(active.IsCompleted);

        provider.ReleaseFirstRead.TrySetResult();
        await active.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, provider.ReadCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ShutdownDrainsManualAndPushedReadsWithoutPublishingLateResults(
        bool fromNotification, bool failAfterCancellation)
    {
        var provider = new LateCompletionProvider(failAfterCancellation);
        await using var monitor = new UsageMonitor(provider);
        await monitor.StartAsync();
        var notifications = 0;
        monitor.SnapshotUpdated += _ => Interlocked.Increment(ref notifications);
        monitor.RefreshFailed += _ => Interlocked.Increment(ref notifications);
        var notify = provider.CaptureNotification();
        var active = fromNotification ? Task.CompletedTask : monitor.RefreshAsync();
        if (fromNotification)
        {
            notify();
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task stopping;
        Task alsoStopping;
        try
        {
            await provider.ReadStarted.Task.WaitAsync(timeout.Token);
            var queued = monitor.RefreshAfterCurrentAsync();
            Assert.False(queued.IsCompleted);
            stopping = monitor.DisposeAsync().AsTask();
            alsoStopping = monitor.DisposeAsync().AsTask();
            await provider.CancellationObserved.Task.WaitAsync(timeout.Token);
            await queued.WaitAsync(timeout.Token);

            Assert.False(stopping.IsCompleted);
            Assert.False(alsoStopping.IsCompleted);
            Assert.Equal(0, provider.DisposeCount);
        }
        finally
        {
            provider.ReleaseRead.TrySetResult();
        }

        await Task.WhenAll(active, stopping, alsoStopping).WaitAsync(timeout.Token);
        // Simulate an event captured by the provider just before unsubscription.
        notify();
        await monitor.RefreshAfterCurrentAsync();
        await monitor.RefreshAsync();
        Assert.Equal(0, notifications);
        Assert.Equal(2, provider.ReadCount);
        Assert.Equal(1, provider.DisposeCount);
    }

    private sealed class LateCompletionProvider(bool failAfterCancellation) : IUsageProvider
    {
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ReadCount { get; private set; }
        public int DisposeCount { get; private set; }

        public event EventHandler? RateLimitsChanged;
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }

        public Action CaptureNotification()
        {
            var handler = RateLimitsChanged;
            return () => handler?.Invoke(this, EventArgs.Empty);
        }

        public async Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default)
        {
            if (++ReadCount == 2)
            {
                using var registration = cancellationToken.Register(() => CancellationObserved.TrySetResult());
                ReadStarted.TrySetResult();
                // A real transport can continue unwinding after cancellation was requested.
                await ReleaseRead.Task;
                if (failAfterCancellation)
                {
                    throw new InvalidOperationException("transport stopped");
                }
            }

            return new UsageSnapshot(new UsageRateLimits([], null, null), DateTimeOffset.Now);
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingUsageProvider : IUsageProvider
    {
        private int _readCount;

        public TaskCompletionSource FirstReadStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseFirstRead { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public int ReadCount => Volatile.Read(ref _readCount);

        public event EventHandler? RateLimitsChanged
        {
            add { }
            remove { }
        }

        public event EventHandler<string>? DiagnosticMessage
        {
            add { }
            remove { }
        }

        public async Task<UsageSnapshot> ReadUsageAsync(
            CancellationToken cancellationToken = default)
        {
            var read = Interlocked.Increment(ref _readCount);
            if (read == 1)
            {
                FirstReadStarted.TrySetResult();
                await ReleaseFirstRead.Task.WaitAsync(cancellationToken);
            }

            return new UsageSnapshot(
                new UsageRateLimits([], PlanType: null, ResetCredits: null),
                FetchedAt: DateTimeOffset.Now);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
