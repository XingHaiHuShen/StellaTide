using System.IO;
using System.Threading.Channels;
using CodexUsageWidget.Application;
using CodexUsageWidget.Domain;

namespace CodexUsageWidget.Tests;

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
        var clock = new FixedClock(today);
        DailyTokenUsage[] local = [new(today, 20), new(yesterday, 30)];
        var accountResponses = Channel.CreateUnbounded<Task<TokenActivitySummary?>>();
        var updates = Channel.CreateUnbounded<TokenActivitySummary?>();
        var accountFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var monitor = new TokenActivityMonitor(
            async stopping => await (await accountResponses.Reader.ReadAsync(stopping)).WaitAsync(stopping),
            (_, _, _) => Volatile.Read(ref local),
            clock);
        monitor.Updated += activity => updates.Writer.TryWrite(activity);
        monitor.DiagnosticMessage += (_, _) => accountFailed.TrySetResult();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        monitor.SetEnabled(true);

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

    private static TokenActivitySummary AccountSummary(params DailyTokenUsage[] daily) =>
        new(10_000, 700, null, null, null, daily);

    private sealed class FixedClock(DateOnly today) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => new(today.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
    }
}
