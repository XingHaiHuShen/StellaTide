using System.Text.Json;
using CodexUsageWidget.Domain;
using CodexUsageWidget.Infrastructure.Codex;

namespace CodexUsageWidget.Tests;

public sealed class CodexUsageProviderTests
{
    [Fact]
    public async Task SlowTokenReadDoesNotDelayQuotaRead()
    {
        var quotaSession = new FakeCodexAppServerSession();
        var tokenSession = new FakeCodexAppServerSession(slow: true);
        await using var provider = new CodexUsageProvider(quotaSession, tokenSession);
        using var caller = new CancellationTokenSource();

        var tokenRead = provider.ReadTokenActivityAsync(caller.Token);
        var snapshot = await provider.ReadUsageAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Single(snapshot.GeneralWindows);
        Assert.Null(snapshot.TokenActivity);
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
        await using var provider = new CodexUsageProvider(quotaSession, tokenSession);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ReadUsageAsync());
        var activity = Assert.IsType<TokenActivitySummary>(await provider.ReadTokenActivityAsync());

        Assert.Equal(100, activity.LifetimeTokens);
    }

    [Fact]
    public async Task QuotaReadSucceedsWhenTokenReadFails()
    {
        var quotaSession = new FakeCodexAppServerSession();
        var tokenSession = new FakeCodexAppServerSession(error: new InvalidOperationException("token activity unavailable"));
        await using var provider = new CodexUsageProvider(quotaSession, tokenSession);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.ReadTokenActivityAsync());
        var snapshot = await provider.ReadUsageAsync();

        Assert.Single(snapshot.GeneralWindows);
    }

    [Fact]
    public async Task DisposalCancelsActiveReadsBeforeDisposingEitherSession()
    {
        var quotaSession = new FakeCodexAppServerSession(slow: true);
        var tokenSession = new FakeCodexAppServerSession(slow: true);
        var provider = new CodexUsageProvider(quotaSession, tokenSession);
        var quotaRead = provider.ReadUsageAsync();
        var tokenRead = provider.ReadTokenActivityAsync();

        await provider.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => quotaRead);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tokenRead);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => provider.ReadTokenActivityAsync());
        Assert.True(quotaSession.Disposed);
        Assert.True(tokenSession.Disposed);
    }

    [Fact]
    public async Task ProviderForwardsRateLimitNotificationsOnly()
    {
        var session = new FakeCodexAppServerSession();
        await using var provider = new CodexUsageProvider(session);
        var notifications = 0;
        provider.RateLimitsChanged += (_, _) => notifications++;
        session.RaiseNotification("thread/updated");
        session.RaiseNotification("account/rateLimits/updated");

        Assert.Equal(1, notifications);
    }

    private sealed class FakeCodexAppServerSession(bool slow = false, Exception? error = null)
        : ICodexAppServerSession
    {
        private readonly JsonElement _rateLimits = ParseAndClone(
            """{ "rateLimits": { "limitId": "codex", "primary": { "usedPercent": 30 } } }""");
        private readonly JsonElement _tokenUsage = ParseAndClone("""{ "summary": { "lifetimeTokens": 100 } }""");
        private int _activeRequests;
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
