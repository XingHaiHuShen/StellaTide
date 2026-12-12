using System.Text.Json;
using CodexUsageWidget.Application;
using CodexUsageWidget.Infrastructure.Codex;
using CodexUsageWidget.Infrastructure.Settings;

namespace CodexUsageWidget.Tests;

public sealed class RateLimitResetAttemptPersistenceTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "CodexUsageWidget.Tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task AnonymousRetryAfterRestartReusesTheUncertainAttemptKey()
    {
        var path = Path.Combine(_directory, "pending-rate-limit-reset.json");
        await using var uncertainSession = new RecordingSession(
            new IOException("Response was lost after submission."));
        var firstConsumer = new CodexRateLimitResetConsumer(
            uncertainSession,
            new RateLimitResetAttemptStore(path));

        await Assert.ThrowsAsync<IOException>(() => firstConsumer.ConsumeAsync(null));

        await using var successfulSession = new RecordingSession("reset");
        var restartedConsumer = new CodexRateLimitResetConsumer(
            successfulSession,
            new RateLimitResetAttemptStore(path));
        var outcome = await restartedConsumer.ConsumeAsync(null);

        Assert.Equal(RateLimitResetOutcome.Reset, outcome);
        Assert.Equal(uncertainSession.IdempotencyKey, successfulSession.IdempotencyKey);
        Assert.False(successfulSession.IncludedCreditId);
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
