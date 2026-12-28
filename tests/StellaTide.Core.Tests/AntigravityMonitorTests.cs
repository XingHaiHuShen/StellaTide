using System.Threading.Channels;
using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Tests;

public sealed class AntigravityMonitorTests
{
    private static readonly SourcePreferences Both = new(true, true);
    private static readonly SourcePreferences Pinned = Both.Pin(QuotaSource.Antigravity);
    private static readonly AntigravityBucket Short = new("short", AntigravityPeriod.FiveHours, .6, null, null, false);
    private static readonly AntigravityQuota Quota = new([Short], []);

    [Fact]
    public async Task EnablingAnUnpinnedSourceQueriesOnceAndRefreshesOnlyOnDemand()
    {
        await using var run = new Run();
        var monitor = run.Monitor;
        monitor.Configure(SourcePreferences.NewInstall);
        monitor.Configure(SourcePreferences.Legacy);
        monitor.Refresh();
        run.Clock.FireQueuedCallback();
        Assert.Empty(run.Created);
        Assert.Equal(new AntigravityReading(), monitor.Current);

        monitor.Configure(Both);
        Assert.True(monitor.Current.Refreshing);
        var first = await run.ReplyAsync(Quota);
        Assert.Equal(new AntigravityReading(Quota, run.Clock.GetUtcNow()), first);
        Assert.Null(run.Clock.Due);
        monitor.Refresh(force: false);
        Assert.Same(first, monitor.Current);

        run.Clock.Advance(600);
        run.Clock.FireQueuedCallback();
        monitor.Configure(Both);
        Assert.Same(first, monitor.Current);
        monitor.Refresh(force: false);
        await run.ReplyAsync(Quota);
        monitor.Refresh();
        await run.ReplyAsync(Quota);
        Assert.Null(run.Clock.Due);
        Assert.Null(Assert.Single(run.Created));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WakeOnlyRechecksDueQuotaOnThePinnedOrVisibleSource(bool pinned, bool viewing)
    {
        await using var run = new Run();
        run.Monitor.Configure(pinned ? Pinned : Both);
        var first = await run.ReplyAsync(Quota);
        run.Clock.JumpWithoutFiring(299);
        run.Monitor.RecheckClock(viewing);
        Assert.Same(first, run.Monitor.Current);
        run.Clock.JumpWithoutFiring(1);
        run.Monitor.RecheckClock(viewing);
        run.Monitor.RecheckClock(viewing);
        if (pinned || viewing)
        {
            Assert.True(run.Monitor.Current.Refreshing);
            await run.ReplyAsync(Quota);
            Assert.Equal(2, run.ReadCount);
        }
        else
        {
            Assert.Same(first, run.Monitor.Current);
            Assert.Equal(1, run.ReadCount);
        }
        Assert.Equal(pinned, run.Clock.Due != null);
    }

    [Fact]
    public async Task IdleHourRunsTwelveScheduledReadsOnlyWhilePinned()
    {
        await using var run = new Run();
        run.Monitor.Configure(Pinned);
        await run.ReplyAsync(Quota);
        var start = run.Clock.GetUtcNow();
        for (int i = 1; i <= 12; i++)
        {
            run.Clock.Advance(299);
            run.Monitor.RecheckClock(viewing: false);
            Assert.Equal(i, run.ReadCount);
            Assert.False(run.Monitor.Current.Refreshing);
            run.Clock.Advance(1);
            await run.ReplyAsync(Quota);
        }
        Assert.Equal(start.AddHours(1), run.Clock.GetUtcNow());
        Assert.Equal(13, run.ReadCount); // one connection read, twelve scheduled reads
        Assert.Single(run.Created);

        run.Monitor.Configure(Both);
        run.Clock.Advance(3600);
        run.Monitor.RecheckClock(viewing: false);
        Assert.False(run.Monitor.Current.Refreshing);
        Assert.Equal(13, run.ReadCount);
        Assert.Null(run.Clock.Due);
    }

    [Fact]
    public async Task ClockCorrectionInvalidatesAFutureReading()
    {
        await using var run = new Run();
        run.Monitor.Configure(Pinned);
        await run.ReplyAsync(Quota);
        run.Clock.JumpWithoutFiring(-3600);
        run.Monitor.RecheckClock(viewing: false);
        await run.ReplyAsync(Quota);
        Assert.Equal(2, run.ReadCount);
        Assert.Equal(run.Clock.GetUtcNow().AddMinutes(5), run.Clock.Due);
    }

    [Fact]
    public async Task ClockCorrectionAfterFailureDoesNotExtendTheBackoff()
    {
        await using var run = new Run();
        run.Monitor.Configure(Pinned);
        (await run.NextAsync()).Result.SetException(new TimeoutException());
        await run.CompletedAsync();
        run.Clock.JumpWithoutFiring(-3600);
        run.Monitor.Refresh(force: false);
        await run.ReplyAsync(Quota);
        Assert.Equal(2, run.ReadCount);
        Assert.Equal(run.Clock.GetUtcNow().AddMinutes(5), run.Clock.Due);
    }

    [Fact]
    public async Task ManualWakeAndTimerRefreshesShareOneInFlightRead()
    {
        await using var run = new Run();
        run.Monitor.Configure(Pinned);
        var request = await run.NextAsync();
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            if (i % 3 == 0) run.Clock.FireQueuedCallback();
            else run.Monitor.Refresh(force: i % 3 == 1);
        })));
        Assert.True(run.Monitor.Current.Refreshing);
        Assert.False(request.Token.IsCancellationRequested);
        request.Result.SetResult(Quota);
        Assert.Same(Quota, (await run.CompletedAsync()).Quota);
        Assert.False(run.Monitor.Current.Refreshing);
        Assert.Equal(run.Clock.GetUtcNow().AddMinutes(5), run.Clock.Due);
        Assert.Equal(1, run.ReadCount);
    }

    [Fact]
    public async Task EarliestValidResetSurvivesPinChangesAndAQueuedTimerAfterWake()
    {
        await using var run = new Run();
        var now = run.Clock.GetUtcNow();
        var week = Short with { Id = "week", Period = AntigravityPeriod.Weekly };
        var due = now.AddSeconds(80);
        run.Monitor.Configure(Pinned);
        var first = await run.ReplyAsync(new(
            [Short with { ResetsAt = now.AddMinutes(3) }, week with { ResetsAt = now }],
            [Short with { Id = "other", RemainingFraction = 0, ResetsAt = due },
                week with { Id = "off", Disabled = true, ResetsAt = now.AddSeconds(10) }]));
        Assert.Equal(due, run.Clock.Due);

        run.Clock.Advance(60);
        run.Monitor.Configure(Pinned.Pin(AntigravityGroup.ThirdParty, DisplayedLimitPreference.Weekly));
        run.Monitor.Refresh(force: false);
        Assert.Same(first, run.Monitor.Current);
        Assert.Equal(due, run.Clock.Due);

        run.Clock.JumpWithoutFiring(20);
        run.Monitor.Configure(Pinned);
        Assert.True(run.Monitor.Current.Refreshing);
        run.Clock.FireQueuedCallback();
        await run.ReplyAsync(Quota);
        run.Clock.FireQueuedCallback();
        Assert.Equal(due.AddMinutes(5), run.Clock.Due);
        Assert.Equal(2, run.ReadCount);
        Assert.Single(run.Created);
    }

    [Fact]
    public async Task UnpinningCancelsBackgroundChecksAndRepinningRefreshesAnOverdueReading()
    {
        await using var run = new Run();
        run.Monitor.Configure(Pinned);
        var first = await run.ReplyAsync(Quota);
        run.Monitor.Configure(Both);
        Assert.Null(run.Clock.Due);
        run.Clock.JumpWithoutFiring(301);
        run.Clock.FireQueuedCallback();
        Assert.Same(first, run.Monitor.Current);
        run.Monitor.Configure(Pinned);
        Assert.True(run.Monitor.Current.Refreshing);
        await run.ReplyAsync(Quota);
        Assert.Single(run.Created);
        Assert.Equal(2, run.ReadCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuerySpanningResetGetsOneFollowUpEvenWhenServerRepeatsTheOldTime(bool pinned)
    {
        await using var run = new Run();
        var reset = run.Clock.GetUtcNow().AddSeconds(60);
        var exhausted = new AntigravityQuota([Short with { RemainingFraction = 0, ResetsAt = reset }], []);
        run.Monitor.Configure(pinned ? Pinned : Both);
        await run.ReplyAsync(exhausted);
        run.Clock.Advance(59);
        run.Monitor.Refresh();
        var query = await run.NextAsync();
        run.Clock.Advance(2);
        query.Result.SetResult(exhausted);
        await run.CompletedAsync();
        if (pinned)
        {
            Assert.Equal(run.Clock.GetUtcNow().AddSeconds(2), run.Clock.Due);
            run.Clock.Advance(2);
        }
        else
        {
            Assert.Null(run.Clock.Due);
            run.Monitor.Refresh(force: false);
        }
        await run.ReplyAsync(exhausted);
        run.Clock.Advance(5);
        run.Monitor.Refresh(force: false);
        Assert.False(run.Monitor.Current.Refreshing);
        Assert.Equal(3, run.ReadCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReopeningOrReplacingAPathDrainsTheOldReadAndRejectsItsLateReply(bool reopen)
    {
        await using var run = new Run();
        run.Monitor.Configure(Pinned);
        await run.ReplyAsync(Quota);
        run.Monitor.Refresh();
        var old = await run.NextAsync();
        if (reopen)
        {
            run.Monitor.Configure(SourcePreferences.Legacy);
            run.Monitor.Refresh();
            Assert.Equal(new AntigravityReading(), run.Monitor.Current);
            Assert.Null(run.Clock.Due);
            run.Monitor.Configure(Pinned);
        }
        else
        {
            run.Monitor.Configure(Pinned with { AgyPath = "superseded" });
            run.Monitor.Configure(Pinned with { AgyPath = "replacement" });
        }

        Assert.True(old.Token.IsCancellationRequested);
        Assert.Equal(new AntigravityReading(Refreshing: true), run.Monitor.Current);
        Assert.Equal(2, run.ReadCount);
        old.Result.SetResult(Quota);
        var current = await run.NextAsync();
        Assert.Equal(reopen ? null : "replacement", current.Path);
        Assert.False(current.Token.IsCancellationRequested);
        Assert.Equal(new AntigravityReading(Refreshing: true), run.Monitor.Current);
        var replacement = new AntigravityQuota([], [Short with { RemainingFraction = 0 }]);
        current.Result.SetResult(replacement);
        Assert.Same(replacement, (await run.CompletedAsync()).Quota);
        Assert.Equal(3, run.ReadCount);
    }

    [Fact]
    public async Task ShutdownCancelsAndDrainsWithoutPublishingALateFailureOrRestarting()
    {
        await using var run = new Run();
        run.Monitor.Configure(Pinned);
        var request = await run.NextAsync();
        var stop = run.Monitor.DisposeAsync().AsTask();
        Assert.True(request.Token.IsCancellationRequested);
        Assert.False(stop.IsCompleted);
        request.Result.SetException(new TimeoutException());
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        run.Clock.FireQueuedCallback();
        run.Monitor.Configure(Pinned);
        run.Monitor.Refresh();
        Assert.Equal(new AntigravityReading(), run.Monitor.Current);
        Assert.Null(run.Clock.Due);
        Assert.Equal(1, run.ReadCount);
    }

    [Fact]
    public async Task FailuresClearTheUnverifiedReadingAndBackOffUntilASuccessfulManualRetry()
    {
        await using var run = new Run();
        run.Monitor.Configure(Pinned);
        await run.ReplyAsync(Quota);
        run.Clock.Advance(300);
        foreach (var minutes in new[] { 5, 10, 20, 40, 40 })
        {
            var request = await run.NextAsync();
            request.Result.SetException(new AntigravityException(AntigravityError.RateLimited));
            var failed = await run.CompletedAsync();
            Assert.Equal(new AntigravityReading(Error: AntigravityError.RateLimited), failed);
            Assert.Equal(run.Clock.GetUtcNow().AddMinutes(minutes), run.Clock.Due);
            run.Clock.Advance(minutes * 60 - 1);
            run.Monitor.Refresh(force: false);
            Assert.Same(failed, run.Monitor.Current);
            run.Clock.Advance(1);
        }

        var last = await run.NextAsync();
        last.Result.SetException(new IOException("synthetic private output"));
        Assert.Equal(new AntigravityReading(Error: AntigravityError.Failed), await run.CompletedAsync());
        run.Monitor.Refresh();
        await run.ReplyAsync(Quota);
        Assert.Equal(run.Clock.GetUtcNow().AddMinutes(5), run.Clock.Due);
        run.Monitor.Refresh();
        Assert.Equal(new AntigravityReading(Error: AntigravityError.Unavailable),
            await run.ReplyAsync(new([], [])));
        Assert.Equal(run.Clock.GetUtcNow().AddMinutes(5), run.Clock.Due);
    }

    private sealed record Request(string? Path, CancellationToken Token)
    {
        public TaskCompletionSource<AntigravityQuota> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Run : IAsyncDisposable
    {
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(5));
        private readonly Channel<Request> _requests = Channel.CreateUnbounded<Request>();
        private readonly Channel<AntigravityReading> _completed = Channel.CreateUnbounded<AntigravityReading>();
        private int _readCount;
        public int ReadCount => Volatile.Read(ref _readCount);
        public List<string?> Created { get; } = [];
        public ResetTestClock Clock { get; } = new();
        public AntigravityMonitor Monitor { get; }

        public Run()
        {
            Monitor = new(path =>
            {
                Created.Add(path);
                return token =>
                {
                    var request = new Request(path, token);
                    Interlocked.Increment(ref _readCount);
                    _requests.Writer.TryWrite(request);
                    // Model a child process that finishes after cancellation.
                    return request.Result.Task.WaitAsync(_timeout.Token);
                };
            }, Clock);
            Monitor.Changed += () =>
            {
                var reading = Monitor.Current;
                if (!reading.Refreshing && (reading.Quota != null || reading.Error != null))
                    _completed.Writer.TryWrite(reading);
            };
        }

        public ValueTask<Request> NextAsync() => _requests.Reader.ReadAsync(_timeout.Token);
        public ValueTask<AntigravityReading> CompletedAsync() => _completed.Reader.ReadAsync(_timeout.Token);

        public async Task<AntigravityReading> ReplyAsync(AntigravityQuota quota)
        {
            (await NextAsync()).Result.SetResult(quota);
            return await CompletedAsync();
        }

        public async ValueTask DisposeAsync()
        {
            var stop = Monitor.DisposeAsync();
            await _timeout.CancelAsync();
            await stop;
            _timeout.Dispose();
        }
    }
}
