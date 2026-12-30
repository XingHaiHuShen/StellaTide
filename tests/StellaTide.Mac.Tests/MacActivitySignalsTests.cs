using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using StellaTide.Application;
using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac.Tests;

public sealed class MacActivitySignalsTests : IDisposable
{
    private readonly string _directory = MacActivityTestPaths.NewDirectory();
    private string PathName => Path.Combine(_directory, "a.sock");
    private UnixDomainSocketEndPoint Endpoint => new(PathName);
    private readonly Channel<CodexActivitySignal> _signals = Channel.CreateUnbounded<CodexActivitySignal>();

    [Fact]
    public void FixtureReportsTheFullUtf8LengthBeforeStartingAListener()
    {
        var directory = new string('星', 35);
        var error = Assert.Throws<PathTooLongException>(() => MacActivityTestPaths.CheckSocketPath(directory));
        Assert.Contains("112 UTF-8 bytes", error.Message);
        Assert.Contains("TEMP", error.Message);
        Assert.DoesNotContain(directory, error.Message);
    }

    private MacActivitySignals Source()
    {
        var source = new MacActivitySignals(_directory);
        source.SignalReceived += signal => _signals.Writer.TryWrite(signal);
        return source;
    }

    private async Task ReportAsync(string name, bool permission = false, string turn = "turn-1",
        CancellationToken token = default)
    {
        var payload = $$"""
            {"hook_event_name":"{{name}}","session_id":"thread_1","turn_id":"{{turn}}",
             "transcript_path":"private path","tool_input":{"command":"private command"},
             "prompt":"private prompt","last_assistant_message":"private answer"}
            """;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        using var output = new MemoryStream();
        // Each real hook gets its own process. Test delivery independently of
        // time spent queued on the test runner's shared thread pool.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await MacActivitySignals.ReportAsync(_directory, permission, input, output, deadline.Token);
        deadline.Token.ThrowIfCancellationRequested();
        Assert.Equal(permission ? "" : "{\"continue\":true}\n", Encoding.UTF8.GetString(output.ToArray()));
    }

    private Task<CodexActivitySignal> NextAsync() =>
        _signals.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task ReceivesOnlyMatchingHookModesAndValidIdsInOrder()
    {
        await using var source = Source();
        await source.StartAsync();
        await source.StartAsync();
        // On Windows a pending Unix socket read can miss EOF after the full
        // frame arrives. Queue the frames behind an empty connection so the
        // listener reads them in order after the writers have closed.
        using var lead = OperatingSystem.IsWindows() ? NewSocket() : null;
        if (lead is not null) await lead.ConnectAsync(Endpoint).WaitAsync(TimeSpan.FromSeconds(2));

        await ReportAsync("PermissionRequest");
        await ReportAsync("UserPromptSubmit", permission: true);
        await ReportAsync("SessionStart");
        await ReportAsync("PermissionRequest", permission: true, turn: "../other");
        await ReportAsync("Stop", turn: new string('x', 257));
        await ReportAsync("UserPromptSubmit");
        await ReportAsync("PermissionRequest", permission: true);
        await ReportAsync("Stop");
        await ReportAsync("Interrupt", turn: "turn-2");
        await ReportAsync("SessionEnd");
        lead?.Shutdown(SocketShutdown.Send);

        foreach (var kind in new[]
        {
            CodexActivitySignalKind.TurnStarted, CodexActivitySignalKind.PermissionRequested,
            CodexActivitySignalKind.TurnStopped, CodexActivitySignalKind.TurnStopped, CodexActivitySignalKind.SessionEnded
        })
        {
            var signal = await NextAsync();
            Assert.Equal(kind, signal.Kind);
            Assert.Equal("thread_1", signal.SessionId);
            Assert.True(signal.TimestampTicks > 0);
            Assert.False(signal.Recovered);
            Assert.Null(signal.QuestionsPending);
            if (kind == CodexActivitySignalKind.SessionEnded) Assert.Null(signal.TurnId);
            else Assert.NotNull(signal.TurnId);
        }
        Assert.False(_signals.Reader.TryRead(out _));
    }

    [Fact]
    public async Task NoListenerOrBrokenInputNeverDecidesOrCreatesState()
    {
        await ReportAsync("PermissionRequest", permission: true);
        await ReportAsync("UserPromptSubmit");
        using var input = new MemoryStream("{"u8.ToArray());
        using var output = new MemoryStream();
        Assert.Equal(0, await MacActivitySignals.RunHookAsync(_directory, true, input, output));
        Assert.Equal(0, output.Length);
        input.Dispose();
        output.Dispose();
        Assert.Equal(0, await MacActivitySignals.RunHookAsync(_directory, false, input, output));
        Assert.False(Directory.Exists(_directory));
    }

    private sealed class StalledInput : MemoryStream
    {
        private readonly TaskCompletionSource<int> _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(_finish.Task);

        protected override void Dispose(bool disposing)
        {
            _finish.TrySetResult(0);
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task StalledInputCannotBlockNormalApproval()
    {
        using var input = new StalledInput();
        using var output = new MemoryStream();
        var exit = await MacActivitySignals.RunHookAsync(_directory, true, input, output)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, exit);
        Assert.Equal(0, output.Length);
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task WireCarriesOnlyTheFourMetadataFields()
    {
        MacActivitySignals.EnsurePrivateDirectory(_directory);
        using var server = NewSocket();
        server.Bind(Endpoint);
        server.Listen();
        await ReportAsync("PermissionRequest", permission: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = await server.AcceptAsync(deadline.Token);
        using var stream = new NetworkStream(client);
        using var frame = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token);
        var root = frame.RootElement;
        Assert.Equal(4, root.EnumerateObject().Count());
        Assert.Equal(3, root.GetProperty("Kind").GetInt32());
        Assert.Equal("thread_1", root.GetProperty("SessionId").GetString());
        Assert.Equal("turn-1", root.GetProperty("TurnId").GetString());
        Assert.True(root.GetProperty("TimestampTicks").GetInt64() > 0);
    }

    [Fact]
    public async Task ParallelHooksSurviveShortConnectionsAndAnIncompleteWriter()
    {
        await using var source = Source();
        await source.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        using var unfinished = NewSocket();
        await unfinished.ConnectAsync(Endpoint, token);
        var turns = Enumerable.Range(1, 18).Select(i => $"t-{i}").ToArray();
        await Task.WhenAll(turns.Select(turn =>
            Task.Run(() => ReportAsync("PermissionRequest", true, turn, token), token)));
        var received = new List<string>();
        foreach (var _ in turns)
        {
            var signal = await _signals.Reader.ReadAsync(token);
            Assert.Equal(CodexActivitySignalKind.PermissionRequested, signal.Kind);
            Assert.Equal("thread_1", signal.SessionId);
            received.Add(signal.TurnId!);
        }
        Assert.Equal(turns.Order(StringComparer.Ordinal), received.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task CannotDisplaceAnotherInstanceAndCanRetryAfterItQuits()
    {
        await using var first = Source();
        await using var second = new MacActivitySignals(_directory);
        second.SignalReceived += _ => _signals.Writer.TryWrite(new(CodexActivitySignalKind.SessionEnded, "second"));
        await first.StartAsync();
        var error = await Record.ExceptionAsync(() => second.StartAsync());
        Assert.True(error is SocketException or IOException);
        await ReportAsync("UserPromptSubmit");
        Assert.Equal("thread_1", (await NextAsync()).SessionId);
        using var stalled = NewSocket();
        await stalled.ConnectAsync(Endpoint);
        await first.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_directory));
        await second.StartAsync();
        await ReportAsync("Stop");
        Assert.Equal("second", (await NextAsync()).SessionId);
    }

    [Fact]
    public async Task NeverUnlinksALiveSocketOwnedByAnIndependentListener()
    {
        MacActivitySignals.EnsurePrivateDirectory(_directory);
        using var server = NewSocket();
        server.Bind(Endpoint);
        server.Listen();
        await using var source = Source();
        var error = await Record.ExceptionAsync(() => source.StartAsync());
        Assert.True(error is SocketException or IOException);
        using var client = NewSocket();
        await client.ConnectAsync(Endpoint).WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task MalformedPartialOversizedAndInternalOnlyFramesCannotChangeState()
    {
        await using var source = Source();
        await source.StartAsync();
        var signal = new CodexActivitySignal(CodexActivitySignalKind.TurnStarted, "other", "turn", DateTime.UtcNow.Ticks);
        foreach (string text in new[]
        {
            "{\"Kind\":0", JsonSerializer.Serialize(signal) + new string(' ', 1024),
            JsonSerializer.Serialize(new { signal.SessionId, signal.TurnId, signal.TimestampTicks }),
            JsonSerializer.Serialize(new { signal.Kind, signal.SessionId, signal.TurnId, signal.TimestampTicks, QuestionsPending = true }),
            JsonSerializer.Serialize(signal with { Kind = CodexActivitySignalKind.ToolBatchCompleted }),
            JsonSerializer.Serialize(signal with { Recovered = true }),
            JsonSerializer.Serialize(signal with { SessionId = "/private/path" }),
            JsonSerializer.Serialize(signal with { TimestampTicks = long.MaxValue })
        })
        {
            using var client = NewSocket();
            await client.ConnectAsync(Endpoint);
            using var stream = new NetworkStream(client);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(text));
            client.Shutdown(SocketShutdown.Send);
        }
        await ReportAsync("Stop");
        Assert.Equal("thread_1", (await NextAsync()).SessionId);
    }

    [Fact]
    public async Task OccupiedPathIsPreservedAndLongMultibytePathFailsBeforeCreatingIt()
    {
        MacActivitySignals.EnsurePrivateDirectory(_directory);
        await File.WriteAllTextAsync(PathName, "preserve");
        await using var source = Source();
        var error = await Record.ExceptionAsync(() => source.StartAsync());
        Assert.True(error is SocketException or IOException);
        Assert.Equal("preserve", await File.ReadAllTextAsync(PathName));
        string tooLong = Path.Combine(_directory, new string('星', 35));
        Assert.Throws<PathTooLongException>(() => MacActivitySignals.EnsurePrivateDirectory(tooLong));
        Assert.False(Directory.Exists(tooLong));
    }

    [DarwinFact]
    [SupportedOSPlatform("macos")]
    public async Task MacRejectsSharedDirectoriesAndLinks()
    {
        MacActivitySignals.EnsurePrivateDirectory(_directory);
        var mode = File.GetUnixFileMode(_directory);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode);
        File.SetUnixFileMode(_directory, mode | UnixFileMode.OtherExecute);
        await using var source = Source();
        await Assert.ThrowsAsync<IOException>(() => source.StartAsync());
        File.SetUnixFileMode(_directory, mode);
        string link = Path.Combine(_directory, "link");
        Directory.CreateSymbolicLink(link, _directory);
        Assert.Throws<IOException>(() => MacActivitySignals.EnsurePrivateDirectory(Path.Combine(link, "other")));
        Assert.False(Directory.Exists(Path.Combine(_directory, "other")));
        string target = Path.Combine(_directory, "unrelated");
        await File.WriteAllTextAsync(target, "preserve");
        File.CreateSymbolicLink(PathName, target);
        await Assert.ThrowsAsync<IOException>(() => source.StartAsync());
        Assert.Equal("preserve", await File.ReadAllTextAsync(target));
    }

    [DarwinFact]
    [SupportedOSPlatform("macos")]
    public async Task MacReclaimsOnlyADisconnectedSocketAfterAnUncleanExit()
    {
        MacActivitySignals.EnsurePrivateDirectory(_directory);
        var temporary = Path.Combine(_directory, "old.sock");
        using (var abandoned = NewSocket())
        {
            abandoned.Bind(new UnixDomainSocketEndPoint(temporary));
            abandoned.Listen();
            // Move the socket node before letting .NET unlink the original name.
            File.Move(temporary, PathName);
        }
        Assert.True(Path.Exists(PathName));
        await using var source = Source();
        await source.StartAsync();
        await ReportAsync("Stop");
        Assert.Equal(CodexActivitySignalKind.TurnStopped, (await NextAsync()).Kind);
    }

    private static Socket NewSocket() => new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
