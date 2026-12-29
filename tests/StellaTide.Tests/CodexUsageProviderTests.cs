using System.Text.Json;
using System.Threading.Channels;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;
using StellaTide.Localization;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

public sealed class CodexUsageProviderTests
{
    [Theory]
    [InlineData("""{"usedPercent":"37"}""", "{}", true)]
    [InlineData("null", "[]", true)]
    [InlineData("null", "{}", false)]
    public async Task AValidWeeklyWindowSurvivesAnUnreadableOrMissingSibling(string primary, string model, bool partial)
    {
        var json = $$"""
            {"accountId":"example","rateLimitsByLimitId":{"codex":{"primary":{{primary}},
              "secondary":{"usedPercent":2,"windowDurationMins":10080} }, "model":{{model}} },
             "rateLimitResetCredits":{"availableCount":1} }
            """;
        await using var usage = new CodexUsageProvider(new FakeCodexAppServerSession(quotaReply: json));
        var snapshot = await usage.ReadUsageAsync();
        var window = Assert.Single(snapshot.GeneralWindows);
        Assert.Equal(10_080, window.WindowDurationMinutes);
        var view = UsageWidgetViewModel.FromSnapshot(snapshot, window);
        Assert.Equal("98%", view.HeadlineRemainingText);
        Assert.Equal(partial ? Strings.Get("Warning_PartialQuota") : null, view.WarningText);
        Assert.Equal(!partial, view.HasResetCredits);
        Assert.Equal(!partial, snapshot.CanUseNextReset);
    }

    [Theory]
    [InlineData("Codex app-server error 401: login required")]
    [InlineData("Codex app-server error -32000: not logged in")]
    public async Task ExplicitSignOutInvalidatesBothIndependentAccountReads(string message)
    {
        var error = new InvalidOperationException(message);
        await using var usage = new CodexUsageProvider(new FakeCodexAppServerSession(error: error));
        await using var tokens = new CodexAccountTokenSource(new FakeCodexAppServerSession(error: error));
        await Assert.ThrowsAsync<UsageSignInRequiredException>(() => usage.ReadUsageAsync());
        await Assert.ThrowsAsync<TokenAccountInvalidatedException>(() => tokens.ReadAsync());
    }

    [Theory]
    [InlineData("launcher failed: login required")]
    [InlineData("Codex app-server error 503: service unavailable")]
    public async Task StartupOrNetworkFailureDoesNotInvalidateAnAccount(string message)
    {
        var error = new InvalidOperationException(message);
        await using var usage = new CodexUsageProvider(new FakeCodexAppServerSession(error: error));
        await using var tokens = new CodexAccountTokenSource(new FakeCodexAppServerSession(error: error));
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => usage.ReadUsageAsync()));
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => tokens.ReadAsync()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyMatchingHistoryRemainsAfterBothIndependentReadsFinish(bool quotaFirst)
    {
        var quota = new FakeCodexAppServerSession(quotaReply: """{ "accountId": "first" }""");
        await using var usage = new UsageMonitor(new CodexUsageProvider(quota));
        if (quotaFirst) await usage.StartAsync();

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = Channel.CreateUnbounded<TokenActivitySummary?>();
        var reads = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var monitor = new TokenActivityMonitor(QuotaSource.Codex, new(true, false), () =>
        {
            var reply = ++reads == 1
                ? """{ "accountId": "other", "summary": { "lifetimeTokens": 100 } }"""
                : """{ "accountId": "first", "summary": { "lifetimeTokens": 200 } }""";
            started.TrySetResult();
            return new CodexAccountTokenSource(new FakeCodexAppServerSession(tokenReply: reply));
        }, (_, _, _, _, _) => new(QuotaSource.Codex, [], null), usage: usage);
        monitor.Start(value => updates.Writer.TryWrite(value.Activity));
        await started.Task.WaitAsync(timeout.Token);
        if (!quotaFirst)
        {
            Assert.Equal(100, (await updates.Reader.ReadAsync(timeout.Token))?.LifetimeTokens);
            await usage.StartAsync();
            Assert.True(updates.Reader.TryRead(out var cleared));
            Assert.Null(cleared);
        }

        monitor.RequestRefresh();
        Assert.Equal(200, (await updates.Reader.ReadAsync(timeout.Token))?.LifetimeTokens);
        Assert.Equal(2, reads);
        Assert.Equal(1, quota.QuotaRequests);
        Assert.Equal(0, quota.TokenRequests);
    }

    [Fact]
    public async Task SlowTokenReadDoesNotDelayQuotaRead()
    {
        var quotaSession = new FakeCodexAppServerSession();
        var tokenSession = new FakeCodexAppServerSession(slow: true);
        await using var provider = new CodexUsageProvider(quotaSession);
        await using var tokens = new CodexAccountTokenSource(tokenSession);
        using var caller = new CancellationTokenSource();

        var tokenRead = tokens.ReadAsync(caller.Token);
        var snapshot = await provider.ReadUsageAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Single(snapshot.GeneralWindows);
        Assert.False(tokenRead.IsCompleted);
        Assert.Equal(1, quotaSession.QuotaRequests);
        Assert.Equal(0, quotaSession.TokenRequests);
        Assert.Equal(0, tokenSession.QuotaRequests);
        Assert.Equal(1, tokenSession.TokenRequests);

        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tokenRead);
    }

    [Fact]
    public async Task TokenReadSucceedsWhenQuotaReadFails()
    {
        var quotaSession = new FakeCodexAppServerSession(error: new InvalidOperationException("quota unavailable"));
        var tokenSession = new FakeCodexAppServerSession();
        await using var provider = new CodexUsageProvider(quotaSession);
        await using var tokens = new CodexAccountTokenSource(tokenSession);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ReadUsageAsync());
        var activity = Assert.IsType<TokenActivitySummary>(await tokens.ReadAsync());

        Assert.Equal(100, activity.LifetimeTokens);
    }

    [Fact]
    public async Task QuotaReadSucceedsWhenTokenReadFails()
    {
        var quotaSession = new FakeCodexAppServerSession();
        var tokenSession = new FakeCodexAppServerSession(error: new InvalidOperationException("token activity unavailable"));
        await using var provider = new CodexUsageProvider(quotaSession);
        await using var tokens = new CodexAccountTokenSource(tokenSession);

        await Assert.ThrowsAsync<InvalidOperationException>(() => tokens.ReadAsync());
        var snapshot = await provider.ReadUsageAsync();

        Assert.Single(snapshot.GeneralWindows);
    }

    [Fact]
    public async Task TokenDisposalDrainsAllItsReadsWithoutCancellingQuota()
    {
        var quotaSession = new FakeCodexAppServerSession(slow: true);
        var tokenSession = new FakeCodexAppServerSession(slow: true);
        await using var provider = new CodexUsageProvider(quotaSession);
        await using var tokens = new CodexAccountTokenSource(tokenSession);
        var quotaRead = provider.ReadUsageAsync();
        var first = tokens.ReadAsync();
        var second = tokens.ReadAsync();

        await tokens.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => tokens.ReadAsync());
        Assert.True(tokenSession.Disposed);
        Assert.False(quotaSession.Disposed);
        Assert.False(quotaRead.IsCompleted);

        await provider.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => quotaRead);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => provider.ReadUsageAsync());
        Assert.True(quotaSession.Disposed);
    }

    [Fact]
    public async Task QuotaDisposalDoesNotCloseTheAccountTokenSession()
    {
        var quotaSession = new FakeCodexAppServerSession();
        var tokenSession = new FakeCodexAppServerSession();
        await using var provider = new CodexUsageProvider(quotaSession);
        await using var tokens = new CodexAccountTokenSource(tokenSession);

        await provider.DisposeAsync();

        Assert.True(quotaSession.Disposed);
        Assert.False(tokenSession.Disposed);
        var activity = Assert.IsType<TokenActivitySummary>(await tokens.ReadAsync());
        Assert.Equal(100, activity.LifetimeTokens);
    }

    [Fact]
    public async Task AReadStraddlingAnAccountChangeIsRepeatedOnceAndNeverReturnsAnAmbiguousAccount()
    {
        var session = new FakeCodexAppServerSession();
        await using var provider = new CodexUsageProvider(session);
        provider.RateLimitsChanged += (_, _) => { }; // An observer alone does not schedule a refresh.
        session.OnQuotaRead = () =>
        {
            session.OnQuotaRead = null;
            session.RaiseNotification("account/updated");
        };

        await provider.ReadUsageAsync();
        Assert.Equal(2, session.QuotaRequests);

        session.OnQuotaRead = () => session.RaiseNotification("account/updated");
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ReadUsageAsync());
        Assert.Equal(4, session.QuotaRequests);
    }

    [Fact]
    public async Task MonitorCoalescesAccountChangesWithoutAnExtraProviderRead()
    {
        var session = new FakeCodexAppServerSession();
        await using var monitor = new UsageMonitor(new CodexUsageProvider(session));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = 0;
        monitor.SnapshotUpdated += _ => ready.TrySetResult();
        monitor.RefreshFailed += _ => failed++;
        session.OnQuotaRead = () =>
        {
            session.OnQuotaRead = null;
            session.RaiseNotification("account/updated");
            session.RaiseNotification("account/updated");
        };

        await monitor.StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, session.QuotaRequests);
        Assert.Equal(0, failed);
        Assert.False(monitor.IsAccountPending);
    }

    [Fact]
    public async Task ProviderForwardsRateLimitAndAccountNotificationsOnly()
    {
        var session = new FakeCodexAppServerSession();
        await using var provider = new CodexUsageProvider(session);
        var notifications = new List<EventArgs>();
        provider.RateLimitsChanged += (_, args) => notifications.Add(args);
        session.RaiseNotification("thread/updated");
        session.RaiseNotification("account/rateLimits/updated");
        session.RaiseNotification("account/updated");

        Assert.Collection(notifications,
            args => Assert.Same(EventArgs.Empty, args),
            args => Assert.IsType<UsageAccountChangedEventArgs>(args));
    }

    private sealed class FakeCodexAppServerSession(
        bool slow = false, Exception? error = null, string? quotaReply = null, string? tokenReply = null)
        : ICodexAppServerSession
    {
        private readonly JsonElement _rateLimits = ParseAndClone(quotaReply ??
            """{ "rateLimits": { "limitId": "codex", "primary": { "usedPercent": 30 } } }""");
        private readonly JsonElement _tokenUsage = ParseAndClone(tokenReply ?? """{ "summary": { "lifetimeTokens": 100 } }""");
        private int _activeRequests;
        public Action? OnQuotaRead { get; set; }
        public int QuotaRequests { get; private set; }
        public int TokenRequests { get; private set; }
        public bool Disposed { get; private set; }

        public event EventHandler<string>? NotificationReceived;
        public event EventHandler<string>? DiagnosticMessage
        {
            add { }
            remove { }
        }

        public async Task<JsonElement> RequestAsync(
            string method,
            object? parameters,
            CancellationToken cancellationToken)
        {
            Assert.Null(parameters);
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement response;
            switch (method)
            {
                case "account/rateLimits/read":
                    QuotaRequests++;
                    response = _rateLimits;
                    OnQuotaRead?.Invoke();
                    break;
                case "account/usage/read":
                    TokenRequests++;
                    response = _tokenUsage;
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected method {method}");
            }

            Interlocked.Increment(ref _activeRequests);
            try
            {
                if (slow)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                if (error is not null)
                {
                    throw error;
                }

                return response;
            }
            finally
            {
                Interlocked.Decrement(ref _activeRequests);
            }
        }

        public void RaiseNotification(string method) =>
            NotificationReceived?.Invoke(this, method);

        public ValueTask DisposeAsync()
        {
            Assert.Equal(0, Volatile.Read(ref _activeRequests));
            Assert.False(Disposed);
            Disposed = true;
            NotificationReceived = null;
            return ValueTask.CompletedTask;
        }

        private static JsonElement ParseAndClone(string json)
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
    }
}
