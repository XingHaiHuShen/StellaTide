using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

public sealed class RateLimitResetAttemptPersistenceTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "StellaTide.Tests",
        Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(null)]
    [InlineData("specific-credit")]
    public async Task RetryAfterRestartReusesTheUncertainAttemptKey(string? creditId)
    {
        var path = Path.Combine(_directory, "pending-rate-limit-reset.json");
        await using var uncertainSession = new RecordingSession(
            new IOException("Response was lost after submission."));
        var firstConsumer = new CodexRateLimitResetConsumer(
            uncertainSession,
            new RateLimitResetAttemptStore(path));

        await Assert.ThrowsAsync<IOException>(() => firstConsumer.ConsumeAsync(creditId));

        await using var successfulSession = new RecordingSession("reset");
        var restartedConsumer = new CodexRateLimitResetConsumer(
            successfulSession,
            new RateLimitResetAttemptStore(path));
        var outcome = await restartedConsumer.ConsumeAsync(creditId);

        Assert.Equal(RateLimitResetOutcome.Reset, outcome);
        Assert.Equal(uncertainSession.IdempotencyKey, successfulSession.IdempotencyKey);
        Assert.Equal(creditId is not null, successfulSession.IncludedCreditId);
    }

    [Fact]
    public void FailedPersistenceBlocksEveryAttemptUntilTheKeyCanBeStored()
    {
        Directory.CreateDirectory(_directory);
        var blockingFile = Path.Combine(_directory, "not-a-directory");
        File.WriteAllText(blockingFile, "occupied");
        var store = new RateLimitResetAttemptStore(
            Path.Combine(blockingFile, "pending-rate-limit-reset.json"));

        Assert.Throws<IOException>(() => store.GetOrCreate(creditId: null));
        Assert.Throws<IOException>(() => store.GetOrCreate(creditId: null));
    }

    [Theory]
    [InlineData(null, "credit")]
    [InlineData("credit", null)]
    public async Task UncertainAnonymousAndAutomaticRequestsCannotOverlap(
        string? previousCredit, string? requestedCredit)
    {
        var path = Path.Combine(_directory, "pending-rate-limit-reset.json");
        var account = new string('A', 64);
        var automatic = new ResetContext(account, DateTimeOffset.UtcNow.AddSeconds(50));
        var manual = new ResetContext(account);
        var previous = previousCredit is null ? manual : automatic;
        var requested = requestedCredit is null ? manual : automatic;
        var key = new RateLimitResetAttemptStore(path).GetOrCreate(previousCredit, previous);
        await using var session = new RecordingSession("reset");
        var store = new RateLimitResetAttemptStore(path);
        IRateLimitResetConsumer consumer = new CodexRateLimitResetConsumer(session, store);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            consumer.ConsumeAsync(requestedCredit, requested, CancellationToken.None));
        Assert.Null(session.IdempotencyKey);
        Assert.Equal(key, store.GetOrCreate(previousCredit, previous));
        store.Complete(previousCredit);
        Assert.Equal(RateLimitResetOutcome.Reset,
            await consumer.ConsumeAsync(requestedCredit, requested, CancellationToken.None));
        Assert.NotEqual(key, session.IdempotencyKey);
    }

    [Theory]
    [InlineData("reset")]
    [InlineData("alreadyRedeemed")]
    public async Task ConfirmedRedemptionBlocksItsOverlapAfterRestart(string outcome)
    {
        var path = Path.Combine(_directory, "pending-rate-limit-reset.json");
        var clock = new UsageResetRefreshTests.Clock();
        var account = new string('A', 64);
        var expiry = clock.GetUtcNow().AddSeconds(60);
        await using var session = new RecordingSession(outcome);
        IRateLimitResetConsumer consumer = new CodexRateLimitResetConsumer(session,
            new RateLimitResetAttemptStore(path, null, clock));
        await consumer.ConsumeAsync("first", new ResetContext(account, expiry), CancellationToken.None);
        clock.Advance(30);
        var restarted = new RateLimitResetAttemptStore(path, null, clock);
        Assert.Equal(new ResetWindow(account, expiry), Assert.Single(restarted.RestoreWindows()));
        Assert.Throws<InvalidOperationException>(() =>
            restarted.GetOrCreate("first", new ResetContext(account, expiry)));
        Assert.Throws<InvalidOperationException>(() =>
            restarted.GetOrCreate("same", new ResetContext(account, expiry)));
        Assert.Throws<InvalidOperationException>(() =>
            restarted.GetOrCreate("neighbor", new ResetContext(account, expiry.AddSeconds(30))));
        Assert.NotEmpty(restarted.GetOrCreate("other", new ResetContext(new string('B', 64), expiry.AddSeconds(30))));
        clock.Advance(30);
        Assert.Throws<InvalidOperationException>(() =>
            restarted.GetOrCreate("neighbor", new ResetContext(account, expiry.AddMilliseconds(59_999))));
        Assert.NotEmpty(restarted.GetOrCreate("later", new ResetContext(account, expiry.AddMinutes(1))));
        clock.Advance(60);
        var remaining = restarted.RestoreWindows();
        Assert.Equal(2, remaining.Count);
        Assert.All(remaining, window => Assert.NotNull(window.RetryCreditId));
        Assert.DoesNotContain("first", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Contains("later", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("nothingToReset")]
    [InlineData("noCredit")]
    public async Task ADefinitiveNonRedemptionLeavesNoSuccessGuard(string outcome)
    {
        var path = Path.Combine(_directory, "attempts.json");
        var clock = new UsageResetRefreshTests.Clock();
        var account = new string('A', 64);
        var expiry = clock.GetUtcNow().AddSeconds(30);
        await using var session = new RecordingSession(outcome);
        IRateLimitResetConsumer consumer = new CodexRateLimitResetConsumer(session,
            new RateLimitResetAttemptStore(path, null, clock));
        await consumer.ConsumeAsync("a", new ResetContext(account, expiry), CancellationToken.None);

        var reopened = new RateLimitResetAttemptStore(path, null, clock);
        Assert.Empty(reopened.RestoreWindows());
        Assert.NotEmpty(reopened.GetOrCreate("b", new ResetContext(account, expiry.AddSeconds(30))));
    }

    [Theory]
    [InlineData("automatic")]
    [InlineData("manual")]
    [InlineData("count-only")]
    public async Task CleanRestartRestoresConsentAndSkipsOnlyTheOverlappingCard(string mode)
    {
        var clock = new UsageResetRefreshTests.Clock();
        var preferences = Path.Combine(_directory, "accounts.txt");
        var attempts = Path.Combine(_directory, "attempts.json");
        await using var session = new RecordingSession("reset");
        var source = new ExpiringCards(clock);
        await using var monitor = new UsageMonitor(source);
        AutoResetService Open(out RateLimitResetUseCase reset)
        {
            var consumer = new CodexRateLimitResetConsumer(session, new RateLimitResetAttemptStore(attempts, null, clock));
            reset = new RateLimitResetUseCase(consumer, monitor);
            return new AutoResetService(monitor, reset, new AutoResetPreferenceStore(preferences), clock);
        }

        var selected = mode == "count-only" ? null : "first";
        await using (var first = Open(out var reset))
        {
            await monitor.RefreshAsync();
            Assert.True(first.TrySetEnabled(true, first.Current));
            Assert.Empty(File.ReadAllLines(preferences));
            if (mode == "automatic")
            {
                await FireAsync(first, clock, 1);
            }
            else
            {
                clock.JumpWithoutFiring(1);
                Assert.Equal(RateLimitResetUseStatus.Reset, (await reset.UseAsync(selected)).Status);
            }
            Assert.Equal(selected, Assert.Single(session.RequestedCredits));
            await first.DisposeAsync();
            Assert.True(first.SaveForCleanExit());
        }
        Assert.Single(File.ReadAllLines(preferences));
        clock.Advance(29);
        source.FirstVisible = false;
        await using var second = Open(out _);
        await monitor.RefreshAsync();
        Assert.True(second.Current.Enabled);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(60), second.Current.NextAttemptAt);
        clock.Advance(29);
        Assert.Single(session.RequestedCredits);
        await FireAsync(second, clock, 1);
        Assert.Equal([selected, "independent"], session.RequestedCredits);
        Assert.True(second.TrySetEnabled(false, second.Current));
        await second.DisposeAsync();
        Assert.True(second.SaveForCleanExit());
        Assert.Empty(File.ReadAllLines(preferences));
    }

    [Fact]
    public async Task CountOnlyReceiptProtectsDetailsFirstSeenAfterRestart()
    {
        var clock = new UsageResetRefreshTests.Clock();
        var path = Path.Combine(_directory, "attempts.json");
        await using var session = new RecordingSession("reset");
        var source = new ExpiringCards(clock) { Details = false };
        await using var monitor = new UsageMonitor(source);
        RateLimitResetUseCase Open() => new(new CodexRateLimitResetConsumer(session,
            new RateLimitResetAttemptStore(path, null, clock)), monitor);
        await monitor.RefreshAsync();
        Assert.Equal(RateLimitResetUseStatus.Reset, (await Open().UseAsync(null)).Status);
        clock.Advance(30);
        source.Details = true;
        await using var service = new AutoResetService(monitor, Open(), null, clock);
        await monitor.RefreshAsync();
        Assert.True(service.TrySetEnabled(true, service.Current));
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(60), service.Current.NextAttemptAt);
        await FireAsync(service, clock, 30);
        Assert.Equal([null, "independent"], session.RequestedCredits);
    }

    [Fact]
    public async Task ManualReplyEnteringTheLastMinuteClosesThatWindowAcrossRestart()
    {
        var clock = new UsageResetRefreshTests.Clock();
        clock.JumpWithoutFiring(-5);
        var path = Path.Combine(_directory, "attempts.json");
        await using var session = new RecordingSession("reset") { BeforeResponse = () => clock.JumpWithoutFiring(10) };
        await using var monitor = new UsageMonitor(new ExpiringCards(clock));
        var reset = new RateLimitResetUseCase(new CodexRateLimitResetConsumer(session,
            new RateLimitResetAttemptStore(path, null, clock)), monitor);
        await using var service = new AutoResetService(monitor, reset, null, clock);
        await monitor.RefreshAsync();
        Assert.True(service.TrySetEnabled(true, service.Current));
        Assert.Equal(RateLimitResetUseStatus.Reset, (await reset.UseAsync("neighbor")).Status);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(60), service.Current.NextAttemptAt);
        var reopened = new RateLimitResetAttemptStore(path, null, clock);
        var expiry = DateTimeOffset.UnixEpoch.AddSeconds(60);
        Assert.Equal(expiry, Assert.Single(reopened.RestoreWindows()).Expiry);
        Assert.Throws<InvalidOperationException>(() =>
            reopened.GetOrCreate("first", new ResetContext(new string('A', 64), expiry)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostManualResultAllowsOnlyTheOriginalKeyAndIndependentWindow(bool lockReceipt)
    {
        var clock = new UsageResetRefreshTests.Clock();
        var path = Path.Combine(_directory, "attempts.json");
        FileStream? locked = null;
        await using var session = lockReceipt
            ? new RecordingSession("reset") { BeforeResponse = () => locked = File.OpenRead(path) }
            : new RecordingSession(new IOException("No response."));
        await using var monitor = new UsageMonitor(new ExpiringCards(clock));
        var reset = new RateLimitResetUseCase(new CodexRateLimitResetConsumer(session,
            new RateLimitResetAttemptStore(path, null, clock)), monitor);
        await monitor.RefreshAsync();
        try
        {
            Assert.Equal(RateLimitResetUseStatus.Failed, (await reset.UseAsync("first")).Status);
        }
        finally
        {
            locked?.Dispose();
        }
        var account = new string('A', 64);
        var reopened = new RateLimitResetAttemptStore(path, null, clock);
        clock.Advance(30);
        Assert.Throws<InvalidOperationException>(() =>
            reopened.GetOrCreate("neighbor", new ResetContext(account, DateTimeOffset.UnixEpoch.AddSeconds(90))));
        Assert.Equal(session.IdempotencyKey, reopened.GetOrCreate("first",
            new ResetContext(account, DateTimeOffset.UnixEpoch.AddSeconds(60))));
        clock.Advance(30);
        Assert.NotEmpty(reopened.GetOrCreate("independent", new ResetContext(account, DateTimeOffset.UnixEpoch.AddSeconds(120))));
    }

    [Fact]
    public async Task RestoredManualRetryKeepsTheSelectedCreditWhenANeighborExpiresLater()
    {
        var clock = new UsageResetRefreshTests.Clock();
        clock.Advance(30);
        var path = Path.Combine(_directory, "attempts.json");
        await using var monitor = new UsageMonitor(new ExpiringCards(clock));
        await using var lost = new RecordingSession(new IOException("Lost response."));
        var manual = new RateLimitResetUseCase(new CodexRateLimitResetConsumer(lost,
            new RateLimitResetAttemptStore(path, null, clock)), monitor);
        await monitor.RefreshAsync();
        Assert.Equal(RateLimitResetUseStatus.Failed, (await manual.UseAsync("first")).Status);

        await using var session = new RecordingSession("alreadyRedeemed");
        var reset = new RateLimitResetUseCase(new CodexRateLimitResetConsumer(session,
            new RateLimitResetAttemptStore(path, null, clock)), monitor);
        await using var service = new AutoResetService(monitor, reset, null, clock);
        await monitor.RefreshAsync();
        Assert.True(service.TrySetEnabled(true, service.Current));
        Assert.Equal(DateTimeOffset.UnixEpoch, service.Current.NextAttemptAt);
        await FireAsync(service, clock, 1);
        Assert.Equal("first", Assert.Single(session.RequestedCredits));
        Assert.Equal(lost.IdempotencyKey, session.IdempotencyKey);
    }

    [Fact]
    public async Task ManualRetryOfAutomaticKeyPreservesTheLaterActiveWindow()
    {
        var clock = new UsageResetRefreshTests.Clock();
        var path = Path.Combine(_directory, "attempts.json");
        var store = new RateLimitResetAttemptStore(path, null, clock);
        var account = new string('A', 64);
        var key = store.GetOrCreate("first", new ResetContext(account, clock.GetUtcNow().AddMinutes(1)));
        clock.Advance(30);
        await using var session = new RecordingSession("alreadyRedeemed");
        await using var monitor = new UsageMonitor(new ExpiringCards(clock));
        var reset = new RateLimitResetUseCase(new CodexRateLimitResetConsumer(session, store), monitor);
        await monitor.RefreshAsync();
        Assert.Equal(RateLimitResetUseStatus.AlreadyRedeemed, (await reset.UseAsync("first")).Status);
        Assert.Equal(key, session.IdempotencyKey);
        clock.Advance(50);
        var reopened = new RateLimitResetAttemptStore(path, null, clock);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(90), Assert.Single(reopened.RestoreWindows()).Expiry);
        Assert.Throws<InvalidOperationException>(() =>
            reopened.GetOrCreate("other", new ResetContext(account, DateTimeOffset.UnixEpoch.AddSeconds(140))));
    }

    [Theory]
    [InlineData("first")]
    [InlineData(null)]
    public async Task AccountChangeAfterKeyPersistenceStopsManualSubmission(string? id)
    {
        var clock = new UsageResetRefreshTests.Clock();
        var path = Path.Combine(_directory, "attempts.json");
        var source = new ExpiringCards(clock);
        await using var monitor = new UsageMonitor(source);
        await monitor.StartAsync();
        await using var session = new RecordingSession("reset") { BeforeWrite = source.SwitchAccount };
        var reset = new RateLimitResetUseCase(new CodexRateLimitResetConsumer(session,
            new RateLimitResetAttemptStore(path, null, clock)), monitor);
        Assert.Equal(RateLimitResetUseStatus.AccountUnverified, (await reset.UseAsync(id)).Status);
        Assert.Empty(session.RequestedCredits);
        Assert.Equal("[]", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevocationAfterPersistenceStopsAutomaticSubmission(bool switchAccount)
    {
        var clock = new UsageResetRefreshTests.Clock();
        var path = Path.Combine(_directory, "attempts.json");
        var source = new ExpiringCards(clock);
        await using var monitor = new UsageMonitor(source);
        await using var session = new RecordingSession("reset");
        var reset = new RateLimitResetUseCase(new CodexRateLimitResetConsumer(session,
            new RateLimitResetAttemptStore(path, null, clock)), monitor);
        await using var service = new AutoResetService(monitor, reset, null, clock);
        await monitor.StartAsync();
        Assert.True(service.TrySetEnabled(true, service.Current));
        var revoked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.BeforeWrite = () =>
        {
            if (switchAccount) source.SwitchAccount();
            else service.TrySetEnabled(false, service.Current);
            revoked.SetResult(!service.Current.Enabled);
        };
        clock.Advance(1);
        Assert.True(await revoked.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await service.DisposeAsync();
        Assert.Empty(session.RequestedCredits);
        Assert.Equal("[]", File.ReadAllText(path));
    }

    [Fact]
    public async Task AutomaticRetryPinsAManualKeyBeforeTheResponseAndRecoversItsCard()
    {
        var clock = new UsageResetRefreshTests.Clock();
        var path = Path.Combine(_directory, "attempts.json");
        var account = new string('A', 64);
        var expiry = clock.GetUtcNow().AddMinutes(1);
        var store = new RateLimitResetAttemptStore(path, null, clock);
        var key = store.GetOrCreate("first", new ResetContext(account));
        Assert.Equal(key, store.GetOrCreate("first", new ResetContext(account, expiry)));
        var restarted = new RateLimitResetAttemptStore(path, null, clock);
        Assert.Throws<InvalidOperationException>(() =>
            restarted.GetOrCreate("neighbor", new ResetContext(account, expiry.AddSeconds(-1))));
        Assert.Equal(new ResetWindow(account, expiry, "first"), Assert.Single(restarted.RestoreWindows()));

        await using var monitor = new UsageMonitor(new ExpiringCards(clock) { EarlierId = true });
        await using var session = new RecordingSession("reset");
        var reset = new RateLimitResetUseCase(new CodexRateLimitResetConsumer(session, restarted), monitor);
        await using var service = new AutoResetService(monitor, reset, null, clock);
        await monitor.RefreshAsync();
        Assert.True(service.TrySetEnabled(true, service.Current));
        await FireAsync(service, clock, 1);
        Assert.Equal("first", Assert.Single(session.RequestedCredits));
        Assert.Equal(key, session.IdempotencyKey);
    }

    private static async Task FireAsync(AutoResetService service, UsageResetRefreshTests.Clock clock, int seconds)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Changed += state =>
        {
            if (!state.IsRunning && state.LastResult is RateLimitResetUseStatus.Reset or RateLimitResetUseStatus.AlreadyRedeemed)
            {
                completed.TrySetResult();
            }
        };
        clock.Advance(seconds);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void CountOnlyRetryCannotReuseAnotherAccountsKey()
    {
        var path = Path.Combine(_directory, "attempts.json");
        var first = new ResetContext(new string('A', 64));
        var key = new RateLimitResetAttemptStore(path).GetOrCreate(null, first);
        var other = new ResetContext(new string('B', 64));
        var afterRestart = new RateLimitResetAttemptStore(path);
        Assert.Throws<InvalidOperationException>(() => afterRestart.GetOrCreate(null, other));
        Assert.Equal(key, afterRestart.GetOrCreate(null, first));
    }

    [Fact]
    public async Task LostAutoResponsePinsTheCardAcrossRestartOnlyForThatAccountsExpiryWindow()
    {
        var path = Path.Combine(_directory, "pending-rate-limit-reset.json");
        var clock = new UsageResetRefreshTests.Clock();
        var account = new string('A', 64);
        var first = new ResetContext(account, clock.GetUtcNow().AddSeconds(58));
        var sibling = new ResetContext(account, clock.GetUtcNow().AddSeconds(59));
        var other = new ResetContext(new string('B', 64));
        await using var session = new RecordingSession(new IOException("Response lost"));
        IRateLimitResetConsumer consumer = new CodexRateLimitResetConsumer(session,
            new RateLimitResetAttemptStore(path, null, clock));
        await Assert.ThrowsAsync<IOException>(() => consumer.ConsumeAsync("first", first, CancellationToken.None));

        var restarted = new RateLimitResetAttemptStore(path, null, clock);
        Assert.Equal(session.IdempotencyKey, restarted.GetOrCreate("first", first));
        Assert.Throws<InvalidOperationException>(() => restarted.GetOrCreate("second", sibling));
        Assert.Throws<InvalidOperationException>(() => restarted.GetOrCreate(null, new ResetContext(account)));
        Assert.NotEmpty(restarted.GetOrCreate(null, other));
        restarted.Complete(null);
        clock.Advance(58);
        Assert.Throws<InvalidOperationException>(() => restarted.GetOrCreate("second", sibling));
        Assert.NotEmpty(restarted.GetOrCreate(null, new ResetContext(account)));
        restarted.Complete(null);
        Assert.NotEmpty(restarted.GetOrCreate("later", new ResetContext(account, clock.GetUtcNow().AddSeconds(60))));
    }

    [Fact]
    public void ManualAttemptsWithoutAnExpiryDoNotPermanentlyBlockOtherManualActions()
    {
        var store = new RateLimitResetAttemptStore(Path.Combine(_directory, "pending-rate-limit-reset.json"));
        var original = store.GetOrCreate("manual");
        Assert.NotEmpty(store.GetOrCreate(null));
        Assert.Equal(original, store.GetOrCreate("manual"));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "credit")]
    [InlineData("credit", null)]
    [InlineData("credit", "credit")]
    public async Task ConflictingLegacyResetBlocksSubmissionUntilTheOldAppConfirmsIt(
        string? previousCredit,
        string? requestedCredit)
    {
        var legacyPath = Path.Combine(_directory, "old", "pending-rate-limit-reset.json");
        var path = Path.Combine(_directory, "new", "pending-rate-limit-reset.json");
        var legacy = new RateLimitResetAttemptStore(legacyPath);
        var previousKey = legacy.GetOrCreate(previousCredit);
        var snapshot = File.ReadAllText(legacyPath);
        await using var session = new RecordingSession("reset");
        var consumer = new CodexRateLimitResetConsumer(session, new RateLimitResetAttemptStore(path, legacyPath));

        await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.ConsumeAsync(requestedCredit));
        Assert.Null(session.IdempotencyKey);
        Assert.False(File.Exists(path));
        Assert.Equal(snapshot, File.ReadAllText(legacyPath));

        legacy.Complete(previousCredit);
        Assert.Equal(RateLimitResetOutcome.Reset, await consumer.ConsumeAsync(requestedCredit));
        Assert.NotNull(session.IdempotencyKey);
        Assert.NotEqual(previousKey, session.IdempotencyKey);
    }

    [Fact]
    public void UnrelatedLegacyCreditDoesNotBlockAnExplicitlySelectedCredit()
    {
        var legacyPath = Path.Combine(_directory, "old", "pending-rate-limit-reset.json");
        var path = Path.Combine(_directory, "new", "pending-rate-limit-reset.json");
        var previousKey = new RateLimitResetAttemptStore(legacyPath).GetOrCreate("first");
        var store = new RateLimitResetAttemptStore(path, legacyPath);

        var key = store.GetOrCreate("second");

        Assert.NotEqual(previousKey, key);
        Assert.Equal(key, new RateLimitResetAttemptStore(path, legacyPath).GetOrCreate("second"));
        Assert.Equal(previousKey, new RateLimitResetAttemptStore(legacyPath).GetOrCreate("first"));
    }

    [Fact]
    public void ANewLegacyAttemptIsDetectedButDoesNotPreventRetryingAnExistingKey()
    {
        var legacyPath = Path.Combine(_directory, "old", "pending-rate-limit-reset.json");
        var path = Path.Combine(_directory, "new", "pending-rate-limit-reset.json");
        var store = new RateLimitResetAttemptStore(path, legacyPath);
        var key = store.GetOrCreate("first");
        Assert.False(Directory.Exists(Path.GetDirectoryName(legacyPath)));

        new RateLimitResetAttemptStore(legacyPath).GetOrCreate(null);

        Assert.Equal(key, store.GetOrCreate("first"));
        Assert.Throws<InvalidOperationException>(() => store.GetOrCreate("second"));
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    public void InvalidLegacyStateBlocksNewKeysWithoutChangingEitherFile(string content)
    {
        Directory.CreateDirectory(_directory);
        var legacyPath = Path.Combine(_directory, "legacy.json");
        var path = Path.Combine(_directory, "pending-rate-limit-reset.json");
        File.WriteAllText(legacyPath, content);
        var store = new RateLimitResetAttemptStore(path, legacyPath);

        Assert.Throws<InvalidOperationException>(() => store.GetOrCreate(null));
        Assert.False(File.Exists(path));
        Assert.Equal(content, File.ReadAllText(legacyPath));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class ExpiringCards(TimeProvider clock) : IUsageProvider
    {
        private string _account = new('A', 64);
        internal bool FirstVisible { get; set; } = true;
        internal bool Details { get; set; } = true;
        internal bool EarlierId { get; init; }
        public event EventHandler? RateLimitsChanged;
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }

        internal void SwitchAccount()
        {
            _account = new string('B', 64);
            RateLimitsChanged?.Invoke(this, new UsageAccountChangedEventArgs());
        }

        public Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default)
        {
            static RateLimitResetCredit Card(string id, int deadline) =>
                new(id, "available", DateTimeOffset.UnixEpoch.AddMinutes(-1), DateTimeOffset.UnixEpoch.AddSeconds(deadline),
                    null, null) { IsCodexRateLimitReset = true };
            var cards = new List<RateLimitResetCredit> { Card("neighbor", 90), Card("independent", 120) };
            if (FirstVisible) cards.Add(Card("first", 60));
            if (EarlierId) cards.Insert(0, Card("another", 60));
            var window = new UsageWindow("general", 75, 300, null);
            var bucket = new UsageLimitBucket("codex", "Codex", true, [window], null, null, null, null);
            return Task.FromResult(new UsageSnapshot(new UsageRateLimits([bucket], null, new(cards.Count, Details ? cards : null))
                { AccountKey = _account }, clock.GetUtcNow()));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingSession : ICodexAppServerSession
    {
        private readonly Exception? _exception;
        private readonly JsonElement _response;

        public RecordingSession(Exception exception)
        {
            _exception = exception;
        }

        public RecordingSession(string outcome)
        {
            using var document = JsonDocument.Parse(
                $$"""{ "outcome": "{{outcome}}" }""");
            _response = document.RootElement.Clone();
        }

        public string? IdempotencyKey { get; private set; }

        public bool IncludedCreditId { get; private set; }
        internal List<string?> RequestedCredits { get; } = [];
        internal Action? BeforeWrite { get; set; }
        internal Action? BeforeResponse { get; init; }

        Task<JsonElement> ICodexAppServerSession.RequestGuardedAsync(
            string method, object parameters, Action beforeSend, CancellationToken cancellationToken)
        {
            BeforeWrite?.Invoke();
            beforeSend();
            return RequestAsync(method, parameters, cancellationToken);
        }

        public event EventHandler<string>? NotificationReceived
        {
            add { }
            remove { }
        }

        public event EventHandler<string>? DiagnosticMessage
        {
            add { }
            remove { }
        }

        public Task<JsonElement> RequestAsync(
            string method,
            object? parameters,
            CancellationToken cancellationToken)
        {
            _ = method;
            cancellationToken.ThrowIfCancellationRequested();
            var json = JsonSerializer.SerializeToElement(parameters);
            IdempotencyKey = json.GetProperty("idempotencyKey").GetString();
            IncludedCreditId = json.TryGetProperty("creditId", out var id);
            RequestedCredits.Add(IncludedCreditId ? id.GetString() : null);
            BeforeResponse?.Invoke();
            return _exception is null
                ? Task.FromResult(_response)
                : Task.FromException<JsonElement>(_exception);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
