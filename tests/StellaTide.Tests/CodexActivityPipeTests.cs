using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex.Hooks;

namespace StellaTide.Tests;

public sealed class CodexActivityPipeTests
{
    [Fact]
    public void DefaultBridgeUsesStellaTidePipeStateAndMutex()
    {
        var command = CodexActivityHookBridge.Command;

        Assert.Equal("StellaTide.Activity.v1", CodexActivityPipeClient.DefaultPipeName);
        Assert.Contains("'StellaTide.Activity.v1'", command, StringComparison.Ordinal);
        Assert.Contains("'StellaTide','activity-state'", command, StringComparison.Ordinal);
        Assert.Contains(@"Local\StellaTide.ActivityState.", command, StringComparison.Ordinal);
        Assert.DoesNotContain("CodexUsageWidget", command, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PowerShellPermissionHookSendsOnlyIdsAndTimeAndNeverDecides()
    {
        var name = UniquePipeName();
        await using var pipe = CreateServer(name);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var connection = pipe.WaitForConnectionAsync(timeout.Token);
        var command = CodexActivityHookBridge.BuildPermissionCommand(name);
        Assert.DoesNotContain("activity-state", command, StringComparison.Ordinal);
        Assert.DoesNotContain("WriteAllText", command, StringComparison.Ordinal);
        var run = RunPermissionHookAsync(command);
        await connection;
        // The hook must be able to finish before the receiving thread gets to read.
        var result = await run;
        Assert.Equal(0, result.Exit);
        Assert.Empty(result.Output);
        Assert.Empty(result.Error);
        var prefix = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(prefix, timeout.Token);
        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        Assert.InRange(length, 1, 4096);
        var data = new byte[length];
        await pipe.ReadExactlyAsync(data, timeout.Token);
        using var payload = JsonDocument.Parse(data);
        var root = payload.RootElement;
        Assert.Equal(4, root.EnumerateObject().Count());
        Assert.Equal((int)CodexActivitySignalKind.PermissionRequested, root.GetProperty("Kind").GetInt32());
        Assert.Equal("session", root.GetProperty("SessionId").GetString());
        Assert.Equal("turn", root.GetProperty("TurnId").GetString());
        Assert.True(root.GetProperty("TimestampTicks").GetInt64() > 0);
    }

    [Fact]
    public async Task UnreachableWidgetDoesNotChangePermissionPromptOrProduceErrors()
    {
        var command = CodexActivityHookBridge.BuildPermissionCommand(UniquePipeName());
        var result = await RunPermissionHookAsync(command);
        Assert.Equal(0, result.Exit);
        Assert.Empty(result.Output);
        Assert.Empty(result.Error);
    }

    private static async Task<(int Exit, string Output, string Error)> RunPermissionHookAsync(string command)
    {
        var startInfo = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", command }
        };
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync("""
            {"hook_event_name":"PermissionRequest","session_id":"session","turn_id":"turn",
             "tool_name":"Bash","tool_input":{"command":"private command","description":"private reason"}}
            """);
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return (process.ExitCode, await stdout, await stderr);
    }

    [Fact]
    public async Task PowerShellBridgeDeliversLifecycleSignalWithoutWidgetExecutable()
    {
        var pipeName = UniquePipeName();
        await using var source = new CodexActivityPipeSignalSource(pipeName);
        var received = new TaskCompletionSource<CodexActivitySignal>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        source.SignalReceived += signal => received.TrySetResult(signal);
        await source.StartAsync();
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(CodexActivityHookBridge.BuildCommand(pipeName));
        using var process = Process.Start(startInfo)!;
        var payload = JsonSerializer.Serialize(new
        {
            hook_event_name = "UserPromptSubmit",
            session_id = "session",
            turn_id = "turn"
        });

        await process.StandardInput.WriteAsync(payload);
        process.StandardInput.Close();
        var outputTask = process.StandardOutput.ReadToEndAsync();
        // This checks signal delivery, not the hook's runtime deadline. Allow for
        // Windows PowerShell cold startup on shared CI runners.
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        var signal = await received.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(0, process.ExitCode);
        Assert.Contains("\"continue\":true", await outputTask, StringComparison.Ordinal);
        Assert.Equal(CodexActivitySignalKind.TurnStarted, signal.Kind);
        Assert.Equal("session", signal.SessionId);
        Assert.Equal("turn", signal.TurnId);
    }

    [Fact]
    public async Task AcceptedStartCannotBeEmittedAfterLaterStop()
    {
        var pipeName = UniquePipeName();
        var source = new CodexActivityPipeSignalSource(pipeName);
        await using var monitor = new CodexActivityMonitor(source);
        var received = new List<CodexActivitySignal>();
        var activityChanges = new List<bool>();
        var firstReceived = new TaskCompletionSource<CodexActivitySignal>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var bothReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SignalReceived += signal =>
        {
            lock (received)
            {
                received.Add(signal);
                firstReceived.TrySetResult(signal);
                if (received.Count == 2)
                {
                    bothReceived.TrySetResult();
                }
            }
        };
        monitor.ActivityChanged += activityChanges.Add;
        await monitor.StartAsync();

        using var startClient = CreateClient(pipeName);
        await startClient.ConnectAsync(1000);
        using var stopClient = CreateClient(pipeName);
        await stopClient.ConnectAsync(1000);

        await WriteSignalAsync(
            stopClient,
            new(CodexActivitySignalKind.TurnStopped, "session", "turn"));
        await Assert.ThrowsAsync<TimeoutException>(() =>
            firstReceived.Task.WaitAsync(TimeSpan.FromMilliseconds(250)));

        await WriteSignalAsync(
            startClient,
            new(CodexActivitySignalKind.TurnStarted, "session", "turn"));
        await bothReceived.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Collection(
            received,
            signal => Assert.Equal(CodexActivitySignalKind.TurnStarted, signal.Kind),
            signal => Assert.Equal(CodexActivitySignalKind.TurnStopped, signal.Kind));
        Assert.Equal([true, false], activityChanges);
        Assert.False(monitor.IsActive);
    }

    [Fact]
    public async Task ClientWithoutServerFinishesQuickly()
    {
        var stopwatch = Stopwatch.StartNew();

        var sent = await CodexActivityPipeClient.TrySendAsync(
            new(CodexActivitySignalKind.TurnStarted, "session", "turn"),
            UniquePipeName(),
            connectTimeoutMilliseconds: 100);

        stopwatch.Stop();
        Assert.False(sent);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), stopwatch.Elapsed.ToString());
    }

    [Fact]
    public async Task StalledAcceptedClientCannotBlockLaterSignalsIndefinitely()
    {
        var pipeName = UniquePipeName();
        await using var source = new CodexActivityPipeSignalSource(
            pipeName,
            readTimeoutMilliseconds: 100);
        var received = new TaskCompletionSource<CodexActivitySignal>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        source.SignalReceived += signal => received.TrySetResult(signal);
        await source.StartAsync();

        using var stalledClient = CreateClient(pipeName);
        await stalledClient.ConnectAsync(1000);
        using var laterClient = CreateClient(pipeName);
        await laterClient.ConnectAsync(1000);
        var expected = new CodexActivitySignal(
            CodexActivitySignalKind.TurnStarted,
            "later-session",
            "later-turn");

        await WriteSignalAsync(laterClient, expected);

        Assert.Equal(expected, await received.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ClientClosingBeforeAcceptPreservesOnlyACompleteFrame(int parts)
    {
        var name = UniquePipeName();
        var signal = new CodexActivitySignal(CodexActivitySignalKind.TurnStarted, "short", "turn");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using (var server = CreateServer(name))
        {
            using (var early = CreateClient(name))
            {
                await early.ConnectAsync(timeout.Token);
                if (parts == 2)
                {
                    await WriteSignalAsync(early, signal).WaitAsync(timeout.Token);
                }
                else if (parts == 1)
                {
                    await early.WriteAsync(BitConverter.GetBytes(64), timeout.Token);
                }
            }
            await CodexActivityPipeSignalSource.WaitForClientAsync(server, timeout.Token);
            Assert.Equal(parts == 2 ? signal : null,
                await CodexActivityPipeSignalSource.ReadClientAsync(server, timeout.Token));
        }

        using var next = CreateServer(name);
        var accepted = CodexActivityPipeSignalSource.WaitForClientAsync(next, timeout.Token);
        using var client = CreateClient(name);
        await client.ConnectAsync(timeout.Token);
        await accepted;
        Assert.True(next.IsConnected);
    }

    [Fact]
    public async Task CancellationStopsListenLoop()
    {
        var source = new CodexActivityPipeSignalSource(UniquePipeName());
        await source.StartAsync();

        await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task ShutdownCancelsAStalledAcceptedClient()
    {
        var pipeName = UniquePipeName();
        var source = new CodexActivityPipeSignalSource(
            pipeName,
            readTimeoutMilliseconds: 10_000);
        await source.StartAsync();
        using var stalledClient = CreateClient(pipeName);
        await stalledClient.ConnectAsync(1000);

        await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }

    private static string UniquePipeName() => $"StellaTide.Tests.{Guid.NewGuid():N}";

    // Match the widget's 4 KiB buffers so a short-lived writer can leave a complete frame.
    private static NamedPipeServerStream CreateServer(string name) => new(
        name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 4096, 4096);

    private static NamedPipeClientStream CreateClient(string pipeName) => new(
        ".",
        pipeName,
        PipeDirection.Out,
        PipeOptions.Asynchronous);

    private static async Task WriteSignalAsync(
        Stream pipe,
        CodexActivitySignal signal)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(signal);
        var lengthPrefix = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(lengthPrefix, payload.Length);
        await pipe.WriteAsync(lengthPrefix);
        await pipe.WriteAsync(payload);
        await pipe.FlushAsync();
    }
}
