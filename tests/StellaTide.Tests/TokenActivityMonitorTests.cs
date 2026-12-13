using System.IO;
using System.Threading.Channels;
using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Tests;

public sealed class TokenActivityMonitorTests
{
    [Fact]
    public void CombineDailyUsagePrefersAccountByDateAndRetainsAccountSummary()
    {
        var today = new DateOnly(2026, 12, 10);
        var yesterday = today.AddDays(-1);
        var account = AccountSummary(
            new DailyTokenUsage(yesterday, 0),
            new DailyTokenUsage(today.AddDays(-5), 300));
        DailyTokenUsage[] local =
        [
            new(today, 240),
            new(yesterday, 700),
            new(today.AddDays(-28), 800),
            new(today.AddDays(1), 900)
        ];

        var merged = Assert.IsType<TokenActivitySummary>(TokenActivitySummary.CombineDailyUsage(account, local, today));

        Assert.Equal(today, merged.WindowEndDate);
        Assert.Equal(account.LifetimeTokens, merged.LifetimeTokens);
        Assert.Equal(account.PeakDailyTokens, merged.PeakDailyTokens);
        Assert.Collection(merged.DailyUsage,
            day => Assert.Equal(new DailyTokenUsage(today.AddDays(-5), 300), day),
            day => Assert.Equal(new DailyTokenUsage(yesterday, 0), day),
            day => Assert.Equal(new DailyTokenUsage(today, 240) { Source = TokenUsageSource.Local }, day));
    }

    [Fact]
    public async Task LocalPublishesWhileAccountIsPendingAndLastAccountDataSurvivesFailure()
    {
        var today = new DateOnly(2026, 12, 10);
        var yesterday = today.AddDays(-1);
        var clock = new TestClock(today);
        DailyTokenUsage[] local = [new(today, 20), new(yesterday, 30)];
        var accountResponses = Channel.CreateUnbounded<Task<TokenActivitySummary?>>();
        var updates = Channel.CreateUnbounded<TokenActivitySummary?>();
        var accountFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var monitor = new TokenActivityMonitor(
            () => new AccountSource(async stopping => await (await accountResponses.Reader.ReadAsync(stopping)).WaitAsync(stopping)),
            (_, _, _) => Volatile.Read(ref local),
            clock);
        monitor.DiagnosticMessage += (_, _) => accountFailed.TrySetResult();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        monitor.Start(activity => updates.Writer.TryWrite(activity));

        var localOnly = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        Assert.Null(localOnly.LifetimeTokens);
        Assert.All(localOnly.DailyUsage, day => Assert.Equal(TokenUsageSource.Local, day.Source));

        Assert.True(accountResponses.Writer.TryWrite(Task.FromResult<TokenActivitySummary?>(
            AccountSummary(new DailyTokenUsage(yesterday, 100)))));
        var mixed = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        Assert.Equal(10_000, mixed.LifetimeTokens);
        Assert.Equal(new DailyTokenUsage(yesterday, 100), mixed.DailyUsage[0]);

        Volatile.Write(ref local, [new(today, 25), new(yesterday, 35)]);
        Assert.True(accountResponses.Writer.TryWrite(Task.FromException<TokenActivitySummary?>(new IOException())));
        monitor.RequestRefresh();

        await accountFailed.Task.WaitAsync(timeout.Token);
        var afterFailure = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        Assert.Equal(new DailyTokenUsage(yesterday, 100), afterFailure.DailyUsage[0]);
        Assert.Equal(new DailyTokenUsage(today, 25) { Source = TokenUsageSource.Local }, afterFailure.DailyUsage[1]);
    }

    [Fact]
    public async Task AccountReadsOnlyOnStartupNewLocalDayAndManualRefreshAndClosesAfterEachAttempt()
    {
        var today = new DateOnly(2026, 12, 10);
        var clock = new TestClock(today);
        var sources = Channel.CreateUnbounded<AccountSource>();
        var localDays = Channel.CreateUnbounded<DateOnly>();
        var attempts = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var monitor = new TokenActivityMonitor(
            () =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                var source = new AccountSource(_ => attempt switch
                {
                    1 => Task.FromException<TokenActivitySummary?>(new IOException()),
                    2 => Task.FromResult<TokenActivitySummary?>(null),
                    _ => Task.FromResult<TokenActivitySummary?>(AccountSummary())
                });
                sources.Writer.TryWrite(source);
                return source;
            },
            (_, day, _) =>
            {
                localDays.Writer.TryWrite(day);
                return [];
            },
            clock, TimeSpan.FromMilliseconds(10));

        async Task CheckAttemptAsync(int expected, DateOnly day)
        {
            var source = await sources.Reader.ReadAsync(timeout.Token);
            await source.Closed.Task.WaitAsync(timeout.Token);
            for (var seen = 0; seen < 3;)
            {
                if (await localDays.Reader.ReadAsync(timeout.Token) == day)
                {
                    seen++;
                }
            }
            Assert.Equal(expected, Volatile.Read(ref attempts));
        }

        monitor.Start(_ => { });
        await CheckAttemptAsync(1, today);
        // The computer slept through two midnights. One fresh account snapshot covers both.
        clock.SetDay(today.AddDays(2));
        await CheckAttemptAsync(2, today.AddDays(2));
        monitor.RequestRefresh();
        await CheckAttemptAsync(3, today.AddDays(2));
        await monitor.DisposeAsync();
        monitor.RequestRefresh();
        Assert.Equal(3, Volatile.Read(ref attempts));
    }

    [Fact]
    public async Task ShutdownCancelsBothWorkersAndDiscardsLateResultsBeforeClosingTheSession()
    {
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var localCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = 0;
        var source = new AccountSource(async stopping =>
        {
            using var registration = stopping.Register(() => cancelled.TrySetResult());
            await readStarted.Task;
            await release.Task;
            return AccountSummary();
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var monitor = new TokenActivityMonitor(() => source, (_, _, stopping) =>
        {
            readStarted.TrySetResult();
            if (stopping.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)))
            {
                localCancelled.TrySetResult();
            }
            return [new DailyTokenUsage(DateOnly.FromDateTime(DateTime.Today), 42)];
        });
        monitor.Start(_ => Interlocked.Increment(ref updates));
        try
        {
            await readStarted.Task.WaitAsync(timeout.Token);
            await source.Started.Task.WaitAsync(timeout.Token);
            var stop = monitor.DisposeAsync().AsTask();
            await Task.WhenAll(cancelled.Task, localCancelled.Task).WaitAsync(timeout.Token);
            Assert.False(stop.IsCompleted);
            Assert.False(source.Disposed);
        }
        finally
        {
            release.TrySetResult();
        }

        await monitor.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        monitor.RequestRefresh();
        Assert.True(source.Disposed);
        Assert.Equal(0, updates);
    }

    private sealed class AccountSource(Func<CancellationToken, Task<TokenActivitySummary?>> read) : IAccountTokenSource
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed => Closed.Task.IsCompleted;
        public Task<TokenActivitySummary?> ReadAsync(CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            return read(cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            Assert.False(Disposed);
            Closed.SetResult();
            return ValueTask.CompletedTask;
        }
    }

    private static TokenActivitySummary AccountSummary(params DailyTokenUsage[] daily) =>
        new(10_000, 700, null, null, null, daily);

    private sealed class TestClock(DateOnly today) : TimeProvider
    {
        private int _dayNumber = today.DayNumber;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public void SetDay(DateOnly day) => Volatile.Write(ref _dayNumber, day.DayNumber);

        public override DateTimeOffset GetUtcNow() =>
            new(DateOnly.FromDayNumber(Volatile.Read(ref _dayNumber)).ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
    }
}
