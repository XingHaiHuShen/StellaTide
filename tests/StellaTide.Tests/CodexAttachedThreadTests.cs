using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Tests;

public sealed class CodexAttachedThreadTests
{
    private const string Main = "00112233-4455-7677-8899-aabbccddeeff";
    private const string Side = "11112233-4455-7677-8899-aabbccddeeff";

    [Fact]
    public async Task MissingSideChatHasItsOwnTitleAndReceiptEvenWhenTheMainChatIsUnread()
    {
        await using var session = new Session(() => Attached());
        var metadata = await new CodexSessionMetadataReader(session).ReadAsync([Main, Side, Side], CancellationToken.None);
        Assert.Equal(new CodexSessionMetadata("Main", "Codex Desktop"), metadata[Main]);
        Assert.Equal(new CodexSessionMetadata("Side chat", "Codex Desktop"), metadata[Side]);
        var states = await new CodexReadStateReader(session).ReadAsync([Main, Side, Side], CancellationToken.None);
        Assert.Equal(CodexReadState.Unread, states[Main]);
        Assert.Equal(CodexReadState.Read, states[Side]);
        Assert.Equal([Side, Side], session.Lookups);
    }

    [Theory]
    [InlineData("""{"revision":"r","firstUnread":{"type":"turn","turnId":"other"}}""", CodexReadState.Unread)]
    [InlineData("""{"firstUnread":null}""", CodexReadState.Unavailable)]
    [InlineData("null", CodexReadState.Unavailable)]
    public async Task MainChatReceiptNeverDismissesAnUnverifiedSideChat(string receipt, CodexReadState expected)
    {
        await using var session = new Session(() => Attached(receipt: receipt), mainRead: true);
        var states = await new CodexReadStateReader(session).ReadAsync([Main, Side], CancellationToken.None);
        Assert.Equal(CodexReadState.Read, states[Main]);
        Assert.Equal(expected, states[Side]);
        Assert.Equal(Side, Assert.Single(session.Lookups));
    }

    [Theory]
    [InlineData(Main, Side)]
    [InlineData(Side, null)]
    [InlineData(Side, Side)]
    public async Task WrongThreadOrOrdinaryForkCannotSupplyASideChatResult(string id, string? owner)
    {
        await using var session = new Session(() => Attached(id, owner));
        var states = await new CodexReadStateReader(session).ReadAsync([Side], CancellationToken.None);
        Assert.Equal(CodexReadState.Unavailable, states[Side]);
        Assert.Empty(await new CodexSessionMetadataReader(session).ReadAsync([Side], CancellationToken.None));
    }

    [Fact]
    public async Task AnUnnamedSideChatNeverInheritsTheParentTitleOrPreview()
    {
        await using var session = new Session(() => Attached(name: null));
        var metadata = await new CodexSessionMetadataReader(session).ReadAsync([Main, Side], CancellationToken.None);
        Assert.Equal(new CodexSessionMetadata(null, "Codex Desktop"), metadata[Side]);
    }

    [Theory]
    [InlineData("vscode", true)]
    [InlineData("subAgent", false)]
    [InlineData("unknown", false)]
    public async Task LookupKeepsTheInteractiveThreadBoundary(string source, bool ephemeral)
    {
        await using var session = new Session(() => Attached(source: source, ephemeral: ephemeral));
        var states = await new CodexReadStateReader(session).ReadAsync([Side], CancellationToken.None);
        Assert.Equal(CodexReadState.Unavailable, states[Side]);
        Assert.Empty(await new CodexSessionMetadataReader(session).ReadAsync([Side], CancellationToken.None));
    }

    [Fact]
    public async Task ListedThreadWithoutAReceiptIsNotQueriedAgain()
    {
        await using var session = new Session(() => Attached(), omitReceipt: true);
        var states = await new CodexReadStateReader(session).ReadAsync([Main], CancellationToken.None);
        Assert.Equal(CodexReadState.Unavailable, states[Main]);
        Assert.Empty(session.Lookups);
    }

    [Fact]
    public async Task EachHoverReadsTheCurrentSideChatTitle()
    {
        var title = "First title";
        await using var session = new Session(() => Attached(name: title));
        var reader = new CodexSessionMetadataReader(session);
        Assert.Equal(title, (await reader.ReadAsync([Side], CancellationToken.None))[Side].Title);
        title = "New title";
        Assert.Equal(title, (await reader.ReadAsync([Side], CancellationToken.None))[Side].Title);
    }

    [Fact]
    public async Task CancellingTheSideChatLookupDiscardsItsLateResponse()
    {
        using var cancellation = new CancellationTokenSource();
        await using var session = new Session(() =>
        {
            cancellation.Cancel();
            return Attached();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new CodexSessionMetadataReader(session).ReadAsync([Side], cancellation.Token));
    }

    [Fact]
    public async Task MissingThreadFailureLeavesListedResultsIntact()
    {
        await using var session = new Session(() => throw new InvalidOperationException("thread not found"));
        var states = await new CodexReadStateReader(session).ReadAsync([Main, Side], CancellationToken.None);
        Assert.Equal(CodexReadState.Unread, states[Main]);
        Assert.Equal(CodexReadState.Unavailable, states[Side]);
        var metadata = await new CodexSessionMetadataReader(session).ReadAsync([Main, Side], CancellationToken.None);
        Assert.Equal("Main", Assert.Single(metadata).Value.Title);
    }

    [Fact]
    public async Task SlowSideChatDoesNotDiscardListedTitlesOrReceiptsOrStartAnotherTimeout()
    {
        const string other = "22222233-4455-7677-8899-aabbccddeeff";
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var receipts = new Session(() => Attached(), stall: true);
        await using var titles = new Session(() => Attached(), stall: true);
        string[] ids = [Main, Side, other];
        var check = new CodexReadStateReader(receipts).ReadAsync(ids, caller.Token);
        var hover = new CodexSessionMetadataReader(titles).ReadAsync(ids, caller.Token);
        var states = await check;
        Assert.Equal(CodexReadState.Unread, states[Main]);
        Assert.Equal(CodexReadState.Unavailable, states[Side]);
        Assert.Equal(CodexReadState.Unavailable, states[other]);
        Assert.Equal("Main", Assert.Single(await hover).Value.Title);
        Assert.Equal(Side, Assert.Single(receipts.Lookups));
        Assert.Equal(Side, Assert.Single(titles.Lookups));
        Assert.False(caller.IsCancellationRequested);
    }

    private static JsonElement Attached(string id = Side, string? owner = Main, string? name = " Side\tchat ",
        string receipt = """{"revision":"r","firstUnread":null}""", string source = "vscode", bool ephemeral = false) =>
        JsonSerializer.SerializeToElement(new
        {
            thread = new
            {
                id, sessionId = Side, attachedToThreadId = owner, forkedFromId = Main,
                source, originator = "Codex Desktop", name, preview = "private", ephemeral
            },
            readState = JsonSerializer.Deserialize<JsonElement>(receipt)
        });

    private sealed class Session(Func<JsonElement> read, bool mainRead = false, bool omitReceipt = false, bool stall = false)
        : ICodexAppServerSession
    {
        public List<string> Lookups { get; } = [];
        public event EventHandler<string>? NotificationReceived { add { } remove { } }
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken cancellationToken)
        {
            Assert.Equal("thread/list", method);
            var ids = JsonSerializer.SerializeToElement(parameters).GetProperty("includedThreadIds").Deserialize<string[]>()!;
            var data = ids.Where(id => id == Main).Select(id => new { id, name = "Main", originator = "Codex Desktop" });
            var readStates = data.Where(_ => !omitReceipt).ToDictionary(t => t.id, _ => new
            {
                revision = "parent",
                firstUnread = mainRead ? null : new { type = "threadStart" }
            });
            return Task.FromResult(JsonSerializer.SerializeToElement(new { data, readStates }));
        }

        public Task<JsonElement> RequestOptionalAsync(string method, object? parameters, CancellationToken cancellationToken)
        {
            if (method == "thread/list")
            {
                return RequestAsync(method, parameters, cancellationToken);
            }
            Assert.Equal("thread/read", method);
            var request = JsonSerializer.SerializeToElement(parameters);
            Assert.False(request.GetProperty("includeTurns").GetBoolean());
            Lookups.Add(request.GetProperty("threadId").GetString()!);
            return stall
                ? new TaskCompletionSource<JsonElement>().Task.WaitAsync(cancellationToken)
                : Task.FromResult(read());
        }
    }
}
