using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Tests;

public sealed class CodexSessionMetadataReaderTests
{
    private const string Session = "00112233-4455-7677-8899-aabbccddeeff";

    [Theory]
    [InlineData("Codex Desktop", "appServer", "Codex Desktop")]
    [InlineData("codex_desktop", "vscode", "Codex Desktop")]
    [InlineData("claudian", "appServer", "Claudian")]
    [InlineData("codex_vscode", null, "VS Code")]
    [InlineData(null, "vscode", "VS Code")]
    [InlineData("codex_cli_rs", "cli", "Codex CLI")]
    [InlineData(null, "exec", "Codex CLI")]
    [InlineData(null, "appServer", null)]
    [InlineData("other-claudian", "appServer", null)]
    [InlineData("custom client", "unknown", null)]
    public async Task ReadsOnlyTheTitleAndRecognizedCreationSource(
        string? originator, string? source, string? expected)
    {
        await using var session = new FakeSession(_ => JsonSerializer.SerializeToElement(new
        {
            data = new[] { new { id = Session, name = "  A\r\nB\tC  ", originator, source, preview = "ignored" } }
        }));
        var result = await new CodexSessionMetadataReader(session).ReadAsync([Session], CancellationToken.None);
        Assert.Equal(new CodexSessionMetadata("A B C", expected), result[Session]);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("\"   \"")]
    public async Task OnlyMatchesTheRequestedThreadIdAndNeverFallsBackToPromptsOrPaths(string name)
    {
        await using var session = new FakeSession(_ => JsonSerializer.Deserialize<JsonElement>($$$"""
            {"data":[
              null, {"id":42}, {"sessionId":"{{{Session}}}","name":"unrelated"},
              {"id":"another-thread","sessionId":"{{{Session}}}","name":"child"},
              {"id":"{{{Session}}}","name":{{{name}}},"preview":"private","cwd":"private",
               "threadSource":"claudian","source":{"custom":"Codex Desktop"},"originator":false}
            ]}
            """));
        var result = await new CodexSessionMetadataReader(session).ReadAsync([Session], CancellationToken.None);
        Assert.Single(result);
        Assert.Equal(new CodexSessionMetadata(null, null), result[Session]);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"data":[]}""")]
    public async Task MissingOrUnsupportedResultsHaveNoMetadata(string json)
    {
        await using var session = new FakeSession(_ => JsonSerializer.Deserialize<JsonElement>(json));
        var result = await new CodexSessionMetadataReader(session).ReadAsync([Session], CancellationToken.None);
        Assert.Empty(result);
    }

    [Fact]
    public async Task OnlyQueriesDistinctValidIdsInBoundedBatches()
    {
        await using var session = new FakeSession(ids => JsonSerializer.SerializeToElement(new
        {
            data = ids.Select(id => new { id, source = "cli" })
        }));
        var reader = new CodexSessionMetadataReader(session);
        Assert.Empty(await reader.ReadAsync([], CancellationToken.None));
        Assert.Empty(await reader.ReadAsync(["bad-id", " " + Session, Guid.Empty.ToString("D")], CancellationToken.None));
        Assert.Empty(session.Batches);
        var ids = Enumerable.Range(0, 205).Select(_ => Guid.NewGuid().ToString("D")).ToArray();
        var result = await reader.ReadAsync([.. ids, ids[0], "invalid"], CancellationToken.None);
        Assert.Equal([100, 100, 5], session.Batches.Select(batch => batch.Length));
        Assert.Equal(ids, session.Batches.SelectMany(batch => batch));
        Assert.Equal(ids.Length, result.Count);
        Assert.All(ids, id => Assert.Equal(new CodexSessionMetadata(null, "Codex CLI"), result[id]));
    }

    [Fact]
    public async Task CancellationAndTransportFailureArePropagated()
    {
        await using var session = new FakeSession(_ => throw new TimeoutException());
        var reader = new CodexSessionMetadataReader(session);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => reader.ReadAsync([Session], new CancellationToken(canceled: true)));
        Assert.Empty(session.Batches);
        await Assert.ThrowsAsync<TimeoutException>(() => reader.ReadAsync([Session], CancellationToken.None));
        Assert.Single(session.Batches);
    }

    [Fact]
    public async Task CancellingHoverLeavesTheRegularReadStateCheckPending()
    {
        var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new FakeSession(_ => throw new InvalidOperationException(), pending.Task);
        using var timeout = new CancellationTokenSource();
        var receipt = new CodexReadStateReader(session).ReadAsync([Session], CancellationToken.None);
        var hover = new CodexSessionMetadataReader(session).ReadAsync([Session], timeout.Token);

        await timeout.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hover.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Single(session.Batches);
        Assert.False(receipt.IsCompleted);
        pending.SetResult(JsonSerializer.SerializeToElement(new
        {
            readStates = new Dictionary<string, object> { [Session] = new { revision = "v1", firstUnread = (string?)null } }
        }));
        var states = await receipt.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(CodexReadState.Read, states[Session]);
    }

    private sealed class FakeSession(Func<string[], JsonElement> respond, Task<JsonElement>? pending = null)
        : ICodexAppServerSession
    {
        public List<string[]> Batches { get; } = [];
        public event EventHandler<string>? NotificationReceived { add { } remove { } }
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }

        public Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken cancellationToken)
        {
            Assert.False(cancellationToken.CanBeCanceled);
            return pending ?? throw new InvalidOperationException("Metadata must use the optional request path.");
        }

        public Task<JsonElement> RequestOptionalAsync(string method, object? parameters, CancellationToken cancellationToken)
        {
            if (method == "thread/read")
            {
                Assert.Equal(Session, JsonSerializer.SerializeToElement(parameters).GetProperty("threadId").GetString());
                return Task.FromResult(default(JsonElement));
            }
            Assert.Equal("thread/list", method);
            var request = JsonSerializer.SerializeToElement(parameters);
            Assert.True(request.GetProperty("useStateDbOnly").GetBoolean());
            Assert.Equal(["appServer", "vscode", "cli", "exec"],
                request.GetProperty("sourceKinds").EnumerateArray().Select(kind => kind.GetString()));
            var ids = request.GetProperty("includedThreadIds").Deserialize<string[]>()!;
            Assert.InRange(ids.Length, 1, 100);
            Assert.Equal(ids.Length, request.GetProperty("limit").GetInt32());
            Batches.Add(ids);
            return pending?.WaitAsync(cancellationToken) ?? Task.FromResult(respond(ids));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
