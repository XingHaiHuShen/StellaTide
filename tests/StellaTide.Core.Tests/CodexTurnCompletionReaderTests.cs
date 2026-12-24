using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Tests;

public sealed class CodexTurnCompletionReaderTests
{
    [Theory]
    [InlineData("Codex app-server error -32600: thread not loaded: session", true)]
    [InlineData("Codex app-server error -32600: thread not loaded: other", false)]
    [InlineData("Codex app-server error -32600: thread not loaded: session ", false)]
    [InlineData("Codex app-server error -32600: thread not loaded: SESSION", false)]
    [InlineData("Codex app-server error -32603: thread not loaded: session", false)]
    [InlineData("Request failed", false)]
    public async Task OnlyExplicitNotLoadedForRequestedSessionCanBackOff(string message, bool notLoaded)
    {
        await using var session = new FakeSession { Failure = new InvalidOperationException(message) };
        var reader = new CodexTurnCompletionReader(session);
        var result = reader.ReadStatusAsync("session", "target-turn", CancellationToken.None);
        if (notLoaded)
        {
            Assert.Equal(new CodexTurnObservation(CodexTurnStatus.NotLoaded), await result);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => result);
        }
    }

    [Theory]
    [InlineData("session", true)]
    [InlineData("other", false)]
    public async Task RedactionPreservesTheExactThreadCheckWithoutExposingItsIdentifier(string thread, bool matches)
    {
        var error = new CodexThreadNotLoadedException(thread);
        Assert.DoesNotContain(thread, error.Message);
        Assert.Null(error.InnerException);
        await using var session = new FakeSession { Failure = error };
        var read = new CodexTurnCompletionReader(session).ReadStatusAsync("session", "target-turn", CancellationToken.None);
        if (matches)
            Assert.Equal(new CodexTurnObservation(CodexTurnStatus.NotLoaded), await read);
        else
            await Assert.ThrowsAsync<CodexThreadNotLoadedException>(() => read);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"data":[{"id":"other","status":"completed","completedAt":1789463298}]}""")]
    [InlineData("""{"data":[{"id":"TARGET-TURN","status":"inProgress"}]}""")]
    [InlineData("""{"data":[{"id":"target-turn","status":42}]}""")]
    [InlineData("""{"data":[{"id":"target-turn","status":"interrupted"}]}""")]
    [InlineData("""{"data":[{"id":"target-turn","status":"completed","completedAt":"invalid"}]}""")]
    public async Task MissingOrMalformedTurnIsUnknown(string json)
    {
        await using var session = new FakeSession(json);
        var reader = new CodexTurnCompletionReader(session);
        Assert.Equal(new CodexTurnObservation(CodexTurnStatus.Unknown),
            await reader.ReadStatusAsync("session", "target-turn", CancellationToken.None));
    }

    [Fact]
    public async Task ExplicitInProgressCanRestoreActivityWithoutCompletedAt()
    {
        await using var session = new FakeSession("""{"data":[{"id":"target-turn","status":"inProgress"}]}""");
        var reader = new CodexTurnCompletionReader(session);
        Assert.Equal(new CodexTurnObservation(CodexTurnStatus.Running),
            await reader.ReadStatusAsync("session", "target-turn", CancellationToken.None));
    }

    [Fact]
    public async Task FindsCompletedTurnOnAnOlderPage()
    {
        await using var session = new FakeSession(
            """{ "data": [{"id":"newer", "status":"inProgress"}], "nextCursor":"older" }""",
            """{ "data": [{"id":"target-turn", "status":"completed", "completedAt":1789463298}], "nextCursor":null }""");
        var reader = new CodexTurnCompletionReader(session);
        Assert.Equal(new CodexTurnObservation(CodexTurnStatus.Completed, DateTimeOffset.FromUnixTimeSeconds(1789463298)),
            await reader.ReadStatusAsync("session", "target-turn", CancellationToken.None));
        Assert.Equal("older", session.LastParameters.GetProperty("cursor").GetString());
    }

    [Fact]
    public async Task RepeatedCursorStopsSearchWithoutInferringStatus()
    {
        const string page = """{"data":[],"nextCursor":"again"}""";
        await using var session = new FakeSession(page, page);
        var reader = new CodexTurnCompletionReader(session);
        Assert.Equal(new CodexTurnObservation(CodexTurnStatus.Unknown),
            await reader.ReadStatusAsync("session", "target-turn", CancellationToken.None));
        Assert.Equal("again", session.LastParameters.GetProperty("cursor").GetString());
    }

    [Fact]
    public async Task CancelledCheckDoesNotQueryTheServer()
    {
        await using var session = new FakeSession();
        var reader = new CodexTurnCompletionReader(session);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.ReadStatusAsync("session", "target-turn", new CancellationToken(canceled: true)));
        Assert.Equal(JsonValueKind.Undefined, session.LastParameters.ValueKind);
    }

    [Theory]
    [InlineData("completed", "1789463298", CodexTurnStatus.Completed)]
    [InlineData("interrupted", "1789463298", CodexTurnStatus.Interrupted)]
    [InlineData("failed", "1789463298", CodexTurnStatus.Failed)]
    [InlineData("interrupted", "null", CodexTurnStatus.Unknown)]
    [InlineData("completed", "null", CodexTurnStatus.Unknown)]
    [InlineData("failed", "null", CodexTurnStatus.Unknown)]
    [InlineData("failed", "0", CodexTurnStatus.Unknown)]
    [InlineData("completed", "-1", CodexTurnStatus.Unknown)]
    [InlineData("completed", "253402300800", CodexTurnStatus.Unknown)]
    [InlineData("interrupted", "1.5", CodexTurnStatus.Unknown)]
    [InlineData("inProgress", "null", CodexTurnStatus.Running)]
    [InlineData("inProgress", "1789463298", CodexTurnStatus.Unknown)]
    [InlineData("unknown", "1789463298", CodexTurnStatus.Unknown)]
    public async Task ReadsStatusAndValidatesTimestampForTheExactTurn(
        string status, string completedAt, CodexTurnStatus expected)
    {
        await using var session = new FakeSession($$"""
            { "data": [
              { "id": "another-turn", "status": "completed", "completedAt": 1789463000 },
              { "id": "target-turn", "status": "{{status}}", "completedAt": {{completedAt}},
                "itemsView": "notLoaded", "items": [] }
            ], "nextCursor": null }
            """);
        var reader = new CodexTurnCompletionReader(session);

        var result = await reader.ReadStatusAsync("session", "target-turn", CancellationToken.None);
        Assert.Equal(expected, result.Status);
        Assert.Equal(expected is CodexTurnStatus.Completed or CodexTurnStatus.Failed or CodexTurnStatus.Interrupted
            ? DateTimeOffset.FromUnixTimeSeconds(1789463298) : (DateTimeOffset?)null, result.CompletedAt);
    }

    private sealed class FakeSession(params string[] results) : ICodexAppServerSession
    {
        private readonly Queue<string> _results = new(results);
        public Exception? Failure { get; init; }
        public JsonElement LastParameters { get; private set; }
        public event EventHandler<string>? NotificationReceived;
        public event EventHandler<string>? DiagnosticMessage;

        public Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken cancellationToken)
        {
            Assert.Equal("thread/turns/list", method);
            if (Failure is not null)
            {
                return Task.FromException<JsonElement>(Failure);
            }
            var request = JsonSerializer.SerializeToElement(parameters);
            LastParameters = request;
            Assert.Equal("session", request.GetProperty("threadId").GetString());
            Assert.Equal("notLoaded", request.GetProperty("itemsView").GetString());
            Assert.Equal("desc", request.GetProperty("sortDirection").GetString());
            using var document = JsonDocument.Parse(_results.Dequeue());
            return Task.FromResult(document.RootElement.Clone());
        }

        public ValueTask DisposeAsync()
        {
            GC.KeepAlive(NotificationReceived);
            GC.KeepAlive(DiagnosticMessage);
            return ValueTask.CompletedTask;
        }
    }
}
