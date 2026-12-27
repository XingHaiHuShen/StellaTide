using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Tests;

public sealed class CodexReadStateReaderTests
{
    private const string Session = "00112233-4455-7677-8899-aabbccddeeff";

    [Theory]
    [InlineData("""{"revision":"v1","firstUnread":null}""", CodexReadState.Read)]
    [InlineData("""{"revision":"v1","firstUnread":{"type":"threadStart"}}""", CodexReadState.Unread)]
    [InlineData("""{"revision":"v2","firstUnread":{"type":"turn","turnId":"older"}}""", CodexReadState.Unread)]
    [InlineData("null", CodexReadState.Unavailable)]
    [InlineData("false", CodexReadState.Unavailable)]
    [InlineData("""{"revision":"v1"}""", CodexReadState.Unavailable)]
    [InlineData("""{"firstUnread":null}""", CodexReadState.Unavailable)]
    [InlineData("""{"revision":1,"firstUnread":null}""", CodexReadState.Unavailable)]
    [InlineData("""{"revision":" ","firstUnread":null}""", CodexReadState.Unavailable)]
    [InlineData("""{"revision":"\uD800","firstUnread":null}""", CodexReadState.Unavailable)]
    [InlineData("""{"revision":"v1","firstUnread":false}""", CodexReadState.Unavailable)]
    [InlineData("""{"revision":"v1","firstUnread":{"type":"unknown"}}""", CodexReadState.Unavailable)]
    [InlineData("""{"revision":"v1","firstUnread":{"type":"turn"}}""", CodexReadState.Unavailable)]
    public async Task OnlyAnExplicitNullPositionInAValidReceiptAcknowledgesAResult(
        string receipt, CodexReadState expected)
    {
        await using var session = new FakeSession(_ => JsonSerializer.Deserialize<JsonElement>($$$"""
            {
              "data": [{"id":"{{{Session}}}","preview":"ignored","readState":{"firstUnread":null,"revision":"other"}}],
              "readStates": {
                "other": {"firstUnread":null,"revision":"v1"},
                "{{{Session}}}": {{{receipt}}}
              }
            }
            """));
        var reader = new CodexReadStateReader(session);
        var states = await reader.ReadAsync([Session], CancellationToken.None);
        Assert.Equal(expected, states[Session]);
        Assert.Single(states);
        Assert.Equal([Session], Assert.Single(session.Batches));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"readStates":null}""")]
    [InlineData("""{"readStates":[]}""")]
    [InlineData("""{"readStates":{"00112233-4455-7677-8899-AABBCCDDEEFF":{"revision":"v1","firstUnread":null}}}""")]
    public async Task UnsupportedOrMissingReceiptsRemainUnavailable(string json)
    {
        using var response = JsonDocument.Parse(json);
        await using var session = new FakeSession(_ => response.RootElement);
        var reader = new CodexReadStateReader(session);
        var states = await reader.ReadAsync([Session], CancellationToken.None);
        Assert.Equal(CodexReadState.Unavailable, states[Session]);
    }

    [Fact]
    public async Task BadStringInAListedIdDoesNotDiscardAValidReceipt()
    {
        const string other = "11112233-4455-7677-8899-aabbccddeeff";
        await using var session = new FakeSession(_ => JsonSerializer.Deserialize<JsonElement>($$$"""
            {
              "data": [{"id":"\uD800"},{"id":"{{{other}}}"}],
              "readStates": {"{{{Session}}}":{"firstUnread":null,"revision":"v1"}}
            }
            """));
        var reader = new CodexReadStateReader(session);
        var states = await reader.ReadAsync([Session, other], default);
        Assert.Equal(CodexReadState.Read, states[Session]);
        Assert.Equal(CodexReadState.Unavailable, states[other]);
    }

    [Fact]
    public async Task OnlyQueriesDistinctValidIdsInBoundedBatches()
    {
        var ids = Enumerable.Range(1, 205).Select(_ => Guid.NewGuid().ToString("D")).ToArray();
        await using var session = new FakeSession(batch => JsonSerializer.SerializeToElement(new
        {
            readStates = batch.ToDictionary(id => id, _ => new { revision = "r", firstUnread = (string?)null })
        }));
        var reader = new CodexReadStateReader(session);
        var result = await reader.ReadAsync([.. ids, ids[0], "invalid"], CancellationToken.None);
        Assert.Equal([100, 100, 5], session.Batches.Select(batch => batch.Length));
        Assert.Equal(ids, session.Batches.SelectMany(batch => batch));
        Assert.All(ids, id => Assert.Equal(CodexReadState.Read, result[id]));
        Assert.Equal(CodexReadState.Unavailable, result["invalid"]);
    }

    [Fact]
    public async Task EmptyOrInvalidFiltersNeverRequestAllThreads()
    {
        await using var session = new FakeSession(_ => throw new InvalidOperationException());
        var reader = new CodexReadStateReader(session);
        Assert.Empty(await reader.ReadAsync([], CancellationToken.None));
        var states = await reader.ReadAsync(["bad-id", " " + Session], CancellationToken.None);
        Assert.All(states.Values, state => Assert.Equal(CodexReadState.Unavailable, state));
        Assert.Empty(session.Batches);
    }

    [Fact]
    public async Task CancellationAndTransportFailuresNeverBecomeReadReceipts()
    {
        await using var session = new FakeSession(_ => throw new TimeoutException());
        var reader = new CodexReadStateReader(session);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => reader.ReadAsync([Session], new CancellationToken(canceled: true)));
        Assert.Empty(session.Batches);
        await Assert.ThrowsAsync<TimeoutException>(() => reader.ReadAsync([Session], CancellationToken.None));
        Assert.Single(session.Batches);
    }

    private sealed class FakeSession(Func<string[], JsonElement> respond) : ICodexAppServerSession
    {
        public List<string[]> Batches { get; } = [];
        public event EventHandler<string>? NotificationReceived;
        public event EventHandler<string>? DiagnosticMessage;

        public Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken cancellationToken)
        {
            Assert.Equal("thread/list", method);
            var request = JsonSerializer.SerializeToElement(parameters);
            Assert.True(request.GetProperty("useStateDbOnly").GetBoolean());
            Assert.Equal(["appServer", "vscode", "cli", "exec"],
                request.GetProperty("sourceKinds").EnumerateArray().Select(e => e.GetString()));
            var ids = request.GetProperty("includedThreadIds").Deserialize<string[]>()!;
            Assert.InRange(ids.Length, 1, 100);
            Assert.Equal(ids.Length, request.GetProperty("limit").GetInt32());
            Batches.Add(ids);
            return Task.FromResult(respond(ids));
        }

        public ValueTask DisposeAsync()
        {
            GC.KeepAlive(NotificationReceived);
            GC.KeepAlive(DiagnosticMessage);
            return ValueTask.CompletedTask;
        }
    }
}
