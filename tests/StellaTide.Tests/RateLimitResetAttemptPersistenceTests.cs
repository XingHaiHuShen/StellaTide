using System.Text.Json;
using StellaTide.Application;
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
            IncludedCreditId = json.TryGetProperty("creditId", out _);
            return _exception is null
                ? Task.FromResult(_response)
                : Task.FromException<JsonElement>(_exception);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
