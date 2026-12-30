using System.ComponentModel;
using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Tests;

public sealed class RateLimitResetUseCaseTests
{
    [Fact]
    public async Task UseReturnsFailureWhenTheResetAdapterCannotStartCodex()
    {
        var provider = new TrackingUsageProvider();
        await using var monitor = new UsageMonitor(provider);
        var useCase = new RateLimitResetUseCase(
            new ThrowingResetConsumer(
                new Win32Exception("The Codex executable could not be found.")),
            monitor);

        await monitor.RefreshAsync();
        var result = await useCase.UseAsync("reset-2");

        Assert.Equal(RateLimitResetUseStatus.Failed, result.Status);
        Assert.Equal("The Codex executable could not be found.", result.ErrorMessage);
        Assert.Equal(2, provider.ReadCount); // initial and preflight, no post-redemption refresh
    }

    private sealed class ThrowingResetConsumer(Exception exception) : IRateLimitResetConsumer
    {
        public Task<RateLimitResetOutcome> ConsumeAsync(
            string? creditId,
            CancellationToken cancellationToken = default)
        {
            _ = creditId;
            _ = cancellationToken;
            return Task.FromException<RateLimitResetOutcome>(exception);
        }
    }

    private sealed class TrackingUsageProvider : IUsageProvider
    {
        private int _readCount;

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

        public Task<UsageSnapshot> ReadUsageAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _readCount);
            return Task.FromResult(new UsageSnapshot(
                new UsageRateLimits([new("codex", "Codex", true, [new("Weekly", 40, 10_080, null)],
                    null, null, null, null)], null, new ResetCreditSummary(1,
                    [new("reset-2", "available", DateTimeOffset.UnixEpoch, null, null, null)]))
                    { AccountKey = "account" },
                FetchedAt: DateTimeOffset.Now));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
