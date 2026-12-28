using System.IO;
using System.Threading.Channels;
using StellaTide.Application;
using StellaTide.Application.Plugins;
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
    public async Task LocalOnlyModeFollowsTheCalendarWithoutAccountRequests()
    {
        var today = new DateOnly(2026, 12, 31);
        var clock = new TestClock(today);
        var updates = Channel.CreateUnbounded<TokenActivitySummary?>();
        var errors = new List<string>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var monitor = new TokenActivityMonitor(QuotaSource.Codex, new(true, false), null,
            (first, last, _, _, _) => new(QuotaSource.Codex, [new(first, 20), new(last, 45)], null), clock, Timeout.InfiniteTimeSpan);
        monitor.DiagnosticMessage += (_, message) => errors.Add(message);
        monitor.Start(value => updates.Writer.TryWrite(value.Activity));
        foreach (var day in new[] { today, today.AddDays(2) })
        {
            if (day != today)
            {
                clock.SetDay(day);
                monitor.RequestRefresh();
            }
            var summary = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
            Assert.Null(summary.LifetimeTokens);
            Assert.Equal(day, summary.WindowEndDate);
            Assert.Equal([day.AddDays(-27), day], summary.DailyUsage.Select(value => value.Date));
            Assert.All(summary.DailyUsage, value => Assert.Equal(TokenUsageSource.Local, value.Source));
        }
        await monitor.DisposeAsync();
        Assert.Empty(errors);
    }

    [Fact]
    public async Task AnalysisOnlyHasNoAccountWorkerAndRecoversFromAReadErrorAcrossMidnight()
    {
        var today = new DateOnly(2026, 12, 31);
        var clock = new TestClock(today);
        var calls = Channel.CreateUnbounded<(DateOnly First, DateOnly Last, TokenModules Modules)>();
        var updates = Channel.CreateUnbounded<TokenReadings>();
        var failures = new List<string>();
        var accounts = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        LocalTokenReading Local(DateOnly first, DateOnly last, bool chart, bool analysis, CancellationToken token)
        {
            calls.Writer.TryWrite((first, last, new(chart, analysis)));
            if (last == today) throw new IOException("private text");
            return new(QuotaSource.Codex, [new(last, 123)], new(QuotaSource.Codex, UsageAnalysisScope.Local, last,
                [new(last, TokenSourceProfile.Codex.Analyze(new(30, 20, 10, 0, 10, 0), null))]));
        }
        var only = new TokenModules(false, true);
        await using var monitor = new TokenActivityMonitor(QuotaSource.Codex, only, () =>
        {
            Interlocked.Increment(ref accounts);
            throw new InvalidOperationException();
        }, Local, clock, Timeout.InfiniteTimeSpan);
        monitor.DiagnosticMessage += (_, message) => failures.Add(message);
        monitor.Start(value => updates.Writer.TryWrite(value));
        var error = await updates.Reader.ReadAsync(timeout.Token);
        Assert.Equal((today.AddDays(-27), today, only), await calls.Reader.ReadAsync(timeout.Token));
        Assert.Null(error.Activity);
        Assert.True(error.Analysis?.IsPartial);
        Assert.DoesNotContain("private text", Assert.Single(failures));

        clock.SetDay(today.AddDays(1));
        monitor.RequestRefresh();
        var next = await updates.Reader.ReadAsync(timeout.Token);
        Assert.Equal((today.AddDays(-26), today.AddDays(1), only), await calls.Reader.ReadAsync(timeout.Token));
        Assert.Null(next.Activity);
        Assert.False(next.Analysis!.IsPartial);
        Assert.Equal(30, Assert.Single(next.Analysis.Days).Totals.Total);
        await monitor.DisposeAsync();
        Assert.Equal(0, Volatile.Read(ref accounts));
    }

    [Fact]
    public async Task DisablingAnalysisCancelsAnActiveScanAndDropsALateReadingWithoutRestartingTheChart()
    {
        var today = new DateOnly(2026, 12, 28);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = Channel.CreateUnbounded<Action>();
        var deliveries = new List<TokenReadings>();
        var errors = new List<Exception>();
        int runs = 0;
        LocalTokenReading Read(DateOnly first, DateOnly last, bool activity, bool analysis, CancellationToken token)
        {
            if (analysis)
            {
                started.TrySetResult(token);
                release.Wait(timeout.Token);
            }
            return new(QuotaSource.Codex, [new(last, analysis ? 42 : 90)],
                analysis ? new(QuotaSource.Codex, UsageAnalysisScope.Local, last, []) : null);
        }
        await using var feed = new DataFeed<TokenReadings>(() =>
        {
            runs++;
            return new TokenActivityMonitor(QuotaSource.Codex, new(true, true), null,
                Read, new TestClock(today), Timeout.InfiniteTimeSpan);
        }, action => posts.Writer.TryWrite(action), errors.Add);
        using var subscription = feed.Subscribe(deliveries.Add);
        try
        {
            var active = await started.Task.WaitAsync(timeout.Token);
            Assert.True(TokenActivityMonitor.ChangeAnalysis(feed, false));
            Assert.True(active.IsCancellationRequested);
        }
        finally { release.Set(); }
        (await posts.Reader.ReadAsync(timeout.Token))();
        Assert.Equal(90, Assert.Single(deliveries[^1].Activity!.DailyUsage).Tokens);
        Assert.All(deliveries, value => Assert.Null(value.Analysis));
        Assert.Equal(1, runs);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task LocalWindowUsesOneScanForBothModulesAndNeverConsultsTheAccountDelegate()
    {
        var today = new DateOnly(2026, 12, 31);
        var delivered = new TaskCompletionSource<TokenReadings>(TaskCreationOptions.RunContinuationsAsynchronously);
        int accounts = 0, scans = 0;
        const QuotaSource client = QuotaSource.Antigravity;
        var modules = new TokenModules(true, true);
        TokenModules requested = default;
        await using var monitor = new TokenActivityMonitor(client, modules, () =>
        {
            Interlocked.Increment(ref accounts);
            return new AccountSource(_ => Task.FromResult<TokenActivitySummary?>(AccountSummary()));
        }, (_, day, chart, analysis, _) =>
        {
            Interlocked.Increment(ref scans);
            requested = new(chart, analysis);
            return new(client, [new(day, 15)], new(client, UsageAnalysisScope.Local, day,
                [new(day, TokenSourceProfile.Antigravity.Analyze(new(15, 10, 3, null, 5, null), null))]));
        }, new TestClock(today), Timeout.InfiniteTimeSpan);
        monitor.Start(value => delivered.TrySetResult(value));
        var result = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await monitor.DisposeAsync();
        Assert.Equal(modules, requested);
        Assert.Equal(1, scans);
        Assert.Equal(0, accounts);
        Assert.Equal(15, result.Activity!.WindowMetrics!.Total);
        Assert.Equal(15, Assert.Single(result.Analysis!.Days).Totals.Total);
    }

    [Fact]
    public async Task ExplicitSignOutRestoresLocalDaysAndClearsSummaryUntilNextSuccess()
    {
        var day = new DateOnly(2026, 12, 10);
        var replies = Channel.CreateUnbounded<Task<TokenActivitySummary?>>();
        var updates = Channel.CreateUnbounded<TokenActivitySummary?>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var monitor = new TokenActivityMonitor(QuotaSource.Codex, new(true, false),
            () => new AccountSource(async token => await (await replies.Reader.ReadAsync(token)).WaitAsync(token)),
            (_, _, _, _, _) => new(QuotaSource.Codex, [new(day, 45)], null), new TestClock(day));
        monitor.Start(value => updates.Writer.TryWrite(value.Activity));
        var local = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        replies.Writer.TryWrite(Task.FromResult<TokenActivitySummary?>(AccountSummary(new DailyTokenUsage(day, 0))));
        var account = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        Assert.Equal(0, Assert.Single(account.DailyUsage).Tokens);

        replies.Writer.TryWrite(Task.FromException<TokenActivitySummary?>(new TokenAccountInvalidatedException("SignIn")));
        monitor.RequestRefresh();
        var signedOut = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        Assert.Null(signedOut.LifetimeTokens);
        Assert.Equal(Assert.Single(local.DailyUsage), Assert.Single(signedOut.DailyUsage));

        replies.Writer.TryWrite(Task.FromResult<TokenActivitySummary?>(AccountSummary() with { LifetimeTokens = 8 }));
        monitor.RequestRefresh();
        Assert.Equal(8, (await updates.Reader.ReadAsync(timeout.Token))?.LifetimeTokens);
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
        await using var monitor = new TokenActivityMonitor(QuotaSource.Codex, new(true, false),
            () => new AccountSource(async stopping => await (await accountResponses.Reader.ReadAsync(stopping)).WaitAsync(stopping)),
            (_, _, _, _, _) => new(QuotaSource.Codex, Volatile.Read(ref local), null),
            clock);
        monitor.DiagnosticMessage += (_, _) => accountFailed.TrySetResult();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        monitor.Start(value => updates.Writer.TryWrite(value.Activity));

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

    [Theory]
    [InlineData("first", "first")]
    [InlineData("first", null)]
    [InlineData(null, "first")]
    public async Task FirstQuotaKeepsHistoryWhenIdentifiersMatchOrOneIsMissing(string? quotaKey, string? historyKey)
    {
        await using var usage = new UsageMonitor(new QuotaProvider { Account = quotaKey });
        var updates = Channel.CreateUnbounded<TokenActivitySummary?>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var monitor = new TokenActivityMonitor(QuotaSource.Codex, new(true, false),
            () => new AccountSource(_ => Task.FromResult<TokenActivitySummary?>(AccountSummary()), historyKey),
            (_, _, _, _, _) => new(QuotaSource.Codex, [], null), usage: usage);
        monitor.Start(value => updates.Writer.TryWrite(value.Activity));
        Assert.Equal(10_000, (await updates.Reader.ReadAsync(timeout.Token))?.LifetimeTokens);

        await usage.StartAsync();
        await usage.RefreshAsync();
        Assert.False(updates.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitConflictDropsCachedTotalsAndDailyOverridesEvenWithoutNewMetrics(bool hasMetrics)
    {
        var today = new DateOnly(2026, 12, 10);
        var zero = new DailyTokenUsage(today, 0);
        await using var usage = new UsageMonitor(new QuotaProvider());
        await usage.StartAsync();
        var updates = Channel.CreateUnbounded<TokenActivitySummary?>();
        var first = new TaskCompletionSource<TokenActivitySummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var monitor = new TokenActivityMonitor(QuotaSource.Codex, new(true, false), () => ++attempts switch
        {
            1 => new AccountSource(token => first.Task.WaitAsync(token), "first"),
            2 => new AccountSource(_ => Task.FromException<TokenActivitySummary?>(new IOException())),
            3 => new AccountSource(_ => Task.FromResult(hasMetrics ? AccountSummary(zero) : null), "other"),
            _ => new AccountSource(_ => Task.FromResult<TokenActivitySummary?>(AccountSummary(zero)), "first")
        }, (_, _, _, _, _) => new(QuotaSource.Codex, [new(today, 45)], null), new TestClock(today), usage: usage);
        monitor.DiagnosticMessage += (_, _) => failed.TrySetResult();
        monitor.Start(value => updates.Writer.TryWrite(value.Activity));

        var local = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        first.SetResult(AccountSummary(zero));
        var account = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        Assert.Equal(zero, Assert.Single(account.DailyUsage));
        monitor.RequestRefresh();
        await failed.Task.WaitAsync(timeout.Token);
        Assert.False(updates.Reader.TryRead(out _));

        monitor.RequestRefresh();
        var fallback = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        Assert.Null(fallback.LifetimeTokens);
        Assert.Null(fallback.PeakDailyTokens);
        Assert.Equal(Assert.Single(local.DailyUsage), Assert.Single(fallback.DailyUsage));

        monitor.RequestRefresh();
        var recovered = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        Assert.Equal(10_000, recovered.LifetimeTokens);
        Assert.Equal(zero, Assert.Single(recovered.DailyUsage));
    }

    [Theory]
    [InlineData(true, "first", "second", true)]
    [InlineData(false, "first", "second", true)]
    [InlineData(false, "first", "first", false)]
    [InlineData(false, "first", null, false)]
    [InlineData(false, null, "second", false)]
    public async Task WithoutQuotaIdentityAnEmptyHistoryClearsOnlyAConflictingAccount(
        bool quotaFailed, string? initialKey, string? emptyKey, bool expectLocal)
    {
        var today = new DateOnly(2026, 12, 10);
        await using var usage = new UsageMonitor(new QuotaProvider { Fail = quotaFailed, Account = null });
        await usage.StartAsync();
        var updates = Channel.CreateUnbounded<TokenActivitySummary?>();
        var first = new TaskCompletionSource<TokenActivitySummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var empty = new AccountSource(_ => Task.FromResult<TokenActivitySummary?>(null), emptyKey);
        var second = AccountSummary(new DailyTokenUsage(today, 18)) with { LifetimeTokens = 456 };
        var attempts = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var monitor = new TokenActivityMonitor(QuotaSource.Codex, new(true, false), () => ++attempts switch
        {
            1 => new AccountSource(token => first.Task.WaitAsync(token), initialKey),
            2 => empty,
            _ => new AccountSource(_ => Task.FromResult<TokenActivitySummary?>(second), "second")
        }, (_, _, _, _, _) => new(QuotaSource.Codex, [new(today, 42)], null), new TestClock(today), usage: usage);
        monitor.Start(value => updates.Writer.TryWrite(value.Activity));
        var local = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        first.SetResult(AccountSummary(new DailyTokenUsage(today, 0)) with { LifetimeTokens = 123 });
        var initial = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        Assert.Equal(123, initial.LifetimeTokens);
        Assert.Equal(0, Assert.Single(initial.DailyUsage).Tokens);

        monitor.RequestRefresh();
        await empty.Closed.Task.WaitAsync(timeout.Token);
        monitor.RequestRefresh();
        if (expectLocal)
        {
            var fallback = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
            Assert.Null(fallback.LifetimeTokens);
            Assert.Equal(Assert.Single(local.DailyUsage), Assert.Single(fallback.DailyUsage));
        }
        var current = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        Assert.Equal(second.LifetimeTokens, current.LifetimeTokens);
        Assert.Equal(Assert.Single(second.DailyUsage), Assert.Single(current.DailyUsage));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitQuotaSignOutClearsHistoryEvenBeforeAnyIdentityArrives(bool quotaFirst)
    {
        var quota = new QuotaProvider { Account = null };
        await using var usage = new UsageMonitor(quota);
        if (quotaFirst) await usage.StartAsync();
        var updates = Channel.CreateUnbounded<TokenActivitySummary?>();
        var reads = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var monitor = new TokenActivityMonitor(QuotaSource.Codex, new(true, false), () => new AccountSource(_ =>
            Task.FromResult<TokenActivitySummary?>(AccountSummary() with { LifetimeTokens = ++reads })),
            (_, _, _, _, _) => new(QuotaSource.Codex, [], null), usage: usage);
        monitor.Start(value => updates.Writer.TryWrite(value.Activity));
        Assert.Equal(1, (await updates.Reader.ReadAsync(timeout.Token))?.LifetimeTokens);
        quota.SignedOut = true;
        if (quotaFirst) await usage.RefreshAsync();
        else await usage.StartAsync();
        Assert.True(usage.IsAccountPending);
        Assert.True(updates.Reader.TryRead(out var empty));
        Assert.Null(empty);
        var pending = usage.AccountGeneration;
        await usage.RefreshAsync();
        Assert.Same(pending, usage.AccountGeneration);

        quota.SignedOut = false;
        await usage.RefreshAsync();
        Assert.False(usage.IsAccountPending);
        Assert.Equal(2, (await updates.Reader.ReadAsync(timeout.Token))?.LifetimeTokens);
    }

    [Theory]
    [InlineData("first")]
    [InlineData(null)]
    public async Task ChangingAccountsDropsOldTotalsEvenWhenNewHistoryFails(string? previousAccount)
    {
        var today = new DateOnly(2026, 12, 10);
        var quota = new QuotaProvider { Account = previousAccount };
        await using var usage = new UsageMonitor(quota);
        await usage.StartAsync();
        var updates = Channel.CreateUnbounded<TokenActivitySummary?>();
        var replies = Channel.CreateUnbounded<Task<TokenActivitySummary?>>();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var monitor = new TokenActivityMonitor(QuotaSource.Codex, new(true, false),
            () => new AccountSource(async token => await (await replies.Reader.ReadAsync(token)).WaitAsync(token)),
            (_, _, _, _, _) => new(QuotaSource.Codex, [new(today, 45)], null), new TestClock(today), usage: usage);
        monitor.DiagnosticMessage += (_, _) => failed.TrySetResult();
        monitor.Start(value => updates.Writer.TryWrite(value.Activity));

        var local = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        var zero = new DailyTokenUsage(today, 0);
        replies.Writer.TryWrite(Task.FromResult<TokenActivitySummary?>(AccountSummary(zero)));
        var first = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        Assert.Equal(zero, Assert.Single(first.DailyUsage));

        replies.Writer.TryWrite(Task.FromException<TokenActivitySummary?>(new IOException()));
        quota.Account = "second";
        await usage.RefreshAsync();

        Assert.True(updates.Reader.TryRead(out var fallback));
        Assert.Null(Assert.IsType<TokenActivitySummary>(fallback).LifetimeTokens);
        Assert.Equal(Assert.Single(local.DailyUsage), Assert.Single(fallback.DailyUsage));
        await failed.Task.WaitAsync(timeout.Token);
        replies.Writer.TryWrite(Task.FromResult<TokenActivitySummary?>(AccountSummary(zero) with { LifetimeTokens = 80 }));
        monitor.RequestRefresh();
        var second = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        Assert.Equal(80, second.LifetimeTokens);
        Assert.Equal(zero, Assert.Single(second.DailyUsage));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LosingTheAccountClearsHistoryAndRejectsLateRepliesAfterSigningBackIn(bool quotaReadFailed)
    {
        var quota = new QuotaProvider();
        await using var usage = new UsageMonitor(quota);
        await usage.StartAsync();
        var quotaFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        usage.RefreshFailed += _ => quotaFailed.TrySetResult();
        var updates = Channel.CreateUnbounded<TokenActivitySummary?>();
        var slowReply = new TaskCompletionSource<TokenActivitySummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new AccountSource(token => slowReply.Task.WaitAsync(token), "first");
        var attempts = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var monitor = new TokenActivityMonitor(QuotaSource.Codex, new(true, false),
            () =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                return attempt == 2 ? slow : new AccountSource(_ =>
                    Task.FromResult<TokenActivitySummary?>(AccountSummary() with { LifetimeTokens = attempt }));
            },
            (_, _, _, _, _) => new(QuotaSource.Codex, [], null), usage: usage);
        monitor.Start(value => updates.Writer.TryWrite(value.Activity));
        var first = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        Assert.Equal(1, first.LifetimeTokens);
        monitor.RequestRefresh();
        await slow.Started.Task.WaitAsync(timeout.Token);

        if (quotaReadFailed)
        {
            quota.Fail = true;
            quota.NotifyAccountChange();
            await quotaFailed.Task.WaitAsync(timeout.Token);
        }
        else
        {
            quota.Account = null;
            await usage.RefreshAsync();
        }

        Assert.True(updates.Reader.TryRead(out var fallback));
        Assert.Null(fallback);
        // Returning to the same fingerprint must not revive a pre-switch reply.
        quota.Fail = false;
        quota.Account = "first";
        await usage.RefreshAsync();
        slowReply.SetResult(AccountSummary() with { LifetimeTokens = 2 });

        var current = Assert.IsType<TokenActivitySummary>(await updates.Reader.ReadAsync(timeout.Token));
        Assert.Equal(3, current.LifetimeTokens);
        Assert.True(slow.Disposed);
    }

    [Fact]
    public async Task AccountReadsOnlyOnStartupNewLocalDayAndManualRefreshAndClosesAfterEachAttempt()
    {
        var quota = new QuotaProvider();
        await using var usage = new UsageMonitor(quota);
        var today = new DateOnly(2026, 12, 10);
        var clock = new TestClock(today);
        var sources = Channel.CreateUnbounded<AccountSource>();
        var localDays = Channel.CreateUnbounded<DateOnly>();
        var attempts = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var monitor = new TokenActivityMonitor(QuotaSource.Codex, new(true, false),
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
            (_, day, _, _, _) =>
            {
                localDays.Writer.TryWrite(day);
                return new(QuotaSource.Codex, [], null);
            },
            clock, TimeSpan.FromMilliseconds(10), usage);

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
        await usage.StartAsync();
        await usage.RefreshAsync();
        // Establishing the first fingerprint and re-reading the same quota are not switches.
        Assert.Equal(1, Volatile.Read(ref attempts));
        // The computer slept through two midnights. One fresh account snapshot covers both.
        clock.SetDay(today.AddDays(2));
        await CheckAttemptAsync(2, today.AddDays(2));
        monitor.RequestRefresh();
        await CheckAttemptAsync(3, today.AddDays(2));
        await monitor.DisposeAsync();
        monitor.RequestRefresh();
        quota.Account = "second";
        await usage.RefreshAsync();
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
        await using var monitor = new TokenActivityMonitor(QuotaSource.Codex, new(true, false), () => source, (_, _, _, _, stopping) =>
        {
            readStarted.TrySetResult();
            if (stopping.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)))
            {
                localCancelled.TrySetResult();
            }
            return new(QuotaSource.Codex, [new DailyTokenUsage(DateOnly.FromDateTime(DateTime.Today), 42)], null);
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

    private sealed class QuotaProvider : IUsageProvider
    {
        public string? Account { get; set; } = "first";
        public bool Fail { get; set; }
        public bool SignedOut { get; set; }
        public event EventHandler? RateLimitsChanged;
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }
        public void NotifyAccountChange() => RateLimitsChanged?.Invoke(this, new UsageAccountChangedEventArgs());
        public Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default) =>
            SignedOut ? Task.FromException<UsageSnapshot>(new UsageSignInRequiredException("SignIn")) :
            Fail ? Task.FromException<UsageSnapshot>(new InvalidOperationException("Quota unavailable")) :
                Task.FromResult(new UsageSnapshot(new UsageRateLimits([], null, null) { AccountKey = Account },
                    DateTimeOffset.UtcNow));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AccountSource(
        Func<CancellationToken, Task<TokenActivitySummary?>> read, string? accountKey = null) : IAccountTokenSource
    {
        public string? AccountKey => accountKey;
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
