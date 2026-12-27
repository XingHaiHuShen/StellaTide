using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;
using StellaTide.Mac.Infrastructure;
using StellaTide.MacCheck;
using StellaTide.MacCheck.Tests;
using static StellaTide.Mac.Tests.ActivityCli;

namespace StellaTide.Mac.Tests;

public sealed class MacActivityConnectionTests
{
    private const string Automatic = "/private/" + FakeCli.Marker + "/codex";
    private const string Selected = "/chosen path/bin/codex";
    // The outer guard must outlast a normal request (10 s). Only deliberately
    // stalled clients use a shorter budget, still allowing the previous client's
    // 3 s teardown and a cold process start on reconnect.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(5);

    private static CliLocation Locate(string? path) =>
        new(path is null ? CliSource.Path : CliSource.Override, path ?? Automatic, path is null, false);

    private static ProcessStartInfo Start(string mode = "normal") => FakeCli.Launch("--activity-cli", mode);

    private static Task<JsonElement> ProbeAsync(MacActivityConnection connection, bool release = false) =>
        connection.RequestAsync("hooks/list", release ? new { release } : null, CancellationToken.None).WaitAsync(Deadline);

    private static async Task<Process> ChildAsync(MacActivityConnection connection) =>
        Process.GetProcessById((await ProbeAsync(connection)).GetProperty("pid").GetInt32());

    [Fact]
    public async Task UndecodableRpcStringsDoNotStopConcurrentReadsOrReachSubscribers()
    {
        await using var connection = new JsonRpcConnection();
        var methods = new ConcurrentQueue<string>();
        connection.NotificationReceived += (_, method) => methods.Enqueue(method);
        connection.Start(Start("unpaired"));
        using var deadline = new CancellationTokenSource(Deadline);
        var broken = connection.RequestAsync("thread/list", null, deadline.Token);
        var good = connection.RequestAsync("hooks/list", null, deadline.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => broken);
        Assert.True((await good).GetProperty("ok").GetBoolean());
        Assert.Empty(methods);
    }

    [Fact]
    public async Task MalformedOutputOnlyFailsTheMatchingRequest()
    {
        foreach (var mode in new[] { "noise-error", "noise-message", "noise-missing" })
        {
            await using var session = new MacActivityConnection(Locate, (_, _) => Start(mode));
            using var child = await ChildAsync(session);
            var broken = session.RequestAsync("thread/list", null, default);
            var good = session.RequestAsync("thread/list", null, default);
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => broken.WaitAsync(Deadline));
            Assert.DoesNotContain(FakeCli.Marker, failure.ToString());
            Assert.Equal("unaffected", (await good.WaitAsync(Deadline)).GetProperty("data")[0].GetProperty("name").GetString());
            Assert.Equal(child.Id, (await ProbeAsync(session)).GetProperty("pid").GetInt32());
        }
    }

    [Fact]
    public async Task ConcurrentReadsAndTrustChecksShareOneLazyClientAndHoverAlwaysGetsTheLatestTitle()
    {
        var launches = new ConcurrentQueue<(string, string)>();
        await using var session = new MacActivityConnection(Locate, (path, argument) =>
        {
            launches.Enqueue((path, argument));
            return Start();
        });
        var events = new ConcurrentQueue<string>();
        session.DiagnosticMessage += (_, message) => events.Enqueue(message);
        session.NotificationReceived += (_, method) => events.Enqueue(method);
        var turns = new CodexTurnCompletionReader(session);
        var states = new CodexReadStateReader(session);
        var titles = new CodexSessionMetadataReader(session);
        Assert.Empty(await states.ReadAsync([], CancellationToken.None));
        Assert.Empty(await titles.ReadAsync(["bad-id"], CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.RequestAsync("hooks/list", null, new CancellationToken(true)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.RequestAsync("turn/start", null, CancellationToken.None));
        Assert.Empty(launches);

        var status = turns.ReadStatusAsync(ThreadId, "turn", CancellationToken.None);
        var read = states.ReadAsync([ThreadId], CancellationToken.None);
        using var child = await ChildAsync(session);
        Assert.Equal(CodexTurnStatus.Completed, (await status).Status);
        Assert.Equal(CodexReadState.Read, (await read)[ThreadId]);
        Assert.Equal(new CodexSessionMetadata("Name 2", "Codex CLI"),
            (await titles.ReadAsync([ThreadId], CancellationToken.None))[ThreadId]);
        Assert.Equal("Name 3", (await titles.ReadAsync([ThreadId], CancellationToken.None))[ThreadId].Title);
        Assert.Equal((Automatic, "app-server"), Assert.Single(launches));
        Assert.Empty(events);

        await turns.DisposeAsync();
        await child.WaitForExitAsync().WaitAsync(Deadline);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => ProbeAsync(session));
    }

    [Fact]
    public async Task CancelledHoverDiscardsItsLateReplyAndLeavesTheReadReceiptAndProcessAlone()
    {
        await using var session = new MacActivityConnection(Locate, (_, _) => Start("hold"));
        using var child = await ChildAsync(session);
        using var cancel = new CancellationTokenSource();
        var receipt = new CodexReadStateReader(session).ReadAsync([ThreadId], CancellationToken.None);
        var hover = new CodexSessionMetadataReader(session).ReadAsync([ThreadId], cancel.Token);
        Assert.Equal(2, (await ProbeAsync(session)).GetProperty("pending").GetInt32());
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hover.WaitAsync(Deadline));
        Assert.False(receipt.IsCompleted);
        Assert.Equal(child.Id, (await ProbeAsync(session, release: true)).GetProperty("pid").GetInt32());
        Assert.Equal(CodexReadState.Read, (await receipt.WaitAsync(Deadline))[ThreadId]);
    }

    [Fact]
    public async Task SelectionCancelsOutstandingReadsAndStartsOnlyTheNewlySelectedCliOnDemand()
    {
        var launches = new ConcurrentQueue<string>();
        await using var session = new MacActivityConnection(Locate, (path, _) =>
        {
            launches.Enqueue(path);
            return Start(path == Automatic ? "hold" : "normal");
        });
        using var original = await ChildAsync(session);
        var read = new CodexReadStateReader(session).ReadAsync([ThreadId], CancellationToken.None);
        Assert.Equal(1, (await ProbeAsync(session)).GetProperty("pending").GetInt32());
        session.SelectExecutable(Selected);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(Deadline));
        await original.WaitForExitAsync().WaitAsync(Deadline);
        Assert.Equal(Automatic, Assert.Single(launches));
        using var replacement = await ChildAsync(session);
        session.SelectExecutable(Selected);
        Assert.Equal(replacement.Id, (await ProbeAsync(session)).GetProperty("pid").GetInt32());
        session.SelectExecutable(null);
        await replacement.WaitForExitAsync().WaitAsync(Deadline);
        await ProbeAsync(session);
        Assert.Equal([Automatic, Selected, Automatic], launches);
    }

    [Theory]
    [InlineData("close")]
    [InlineData("hold")]
    [InlineData("bad-init")]
    [InlineData("init-timeout")]
    public async Task DisconnectAndTimeoutAllowTheNextCheckToReconnect(string mode)
    {
        int launches = 0;
        var stalled = mode is "hold" or "init-timeout";
        await using var session = new MacActivityConnection(Locate, (_, _) =>
            Interlocked.Increment(ref launches) == 1
                ? mode is "bad-init" or "init-timeout" ? FakeCli.Launch(mode) : Start(mode)
                : Start(), requestTimeout: stalled ? StallTimeout : null);
        if (mode is "hold" or "close") await ProbeAsync(session);
        var turns = new CodexTurnCompletionReader(session);
        var failure = await Record.ExceptionAsync(() => turns.ReadStatusAsync(ThreadId, "turn", CancellationToken.None)
            .WaitAsync(Deadline));
        if (stalled)
            Assert.Equal("Activity.TimedOut", Assert.IsType<TimeoutException>(failure).Message);
        else
            Assert.Equal(mode == "bad-init" ? "Activity.InvalidReply" : "Activity.Disconnected",
                Assert.IsType<InvalidOperationException>(failure).Message);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain(FakeCli.Marker, failure.ToString());
        var reconnected = await turns.ReadStatusAsync(ThreadId, "turn", CancellationToken.None).WaitAsync(Deadline);
        Assert.Equal(CodexTurnStatus.Completed, reconnected.Status);
        Assert.Equal(2, launches);
    }

    [Fact]
    public async Task AStalledOptionalTrustCheckCanRecoverBeforeAnySessionsAreTracked()
    {
        int launches = 0;
        await using var session = new MacActivityConnection(Locate, (_, _) =>
            Start(Interlocked.Increment(ref launches) == 1 ? "hold-trust" : "normal"),
            requestTimeout: StallTimeout);
        // Complete the handshake first so a slow launch cannot satisfy the timeout assertion.
        await session.RequestOptionalAsync("hooks/list", new { release = true }, CancellationToken.None).WaitAsync(Deadline);
        var failure = await Assert.ThrowsAsync<TimeoutException>(() =>
            session.RequestOptionalAsync("hooks/list", null, CancellationToken.None).WaitAsync(Deadline));
        Assert.Equal("Activity.TimedOut", failure.Message);
        var reply = await session.RequestOptionalAsync("hooks/list", null, CancellationToken.None).WaitAsync(Deadline);
        Assert.Equal(0, reply.GetProperty("pending").GetInt32());
        Assert.Equal(2, launches);
    }

    [Fact]
    public async Task SwitchingDuringStartupCancelsTheOldHandshakeBeforeTheNextRequest()
    {
        var starting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new MacActivityConnection(Locate, (path, _) =>
        {
            if (path == Selected) return Start();
            starting.TrySetResult();
            return FakeCli.Launch("init-timeout");
        });
        var previous = ProbeAsync(session);
        await starting.Task.WaitAsync(Deadline);
        session.SelectExecutable(Selected);
        var replacement = ProbeAsync(session);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => previous);
        Assert.Equal(0, (await replacement).GetProperty("pending").GetInt32());
    }

    [Theory]
    [InlineData("unloaded")]
    [InlineData("different")]
    [InlineData("private")]
    public async Task RedactedErrorsKeepOnlyAnExactNotLoadedSignal(string mode)
    {
        await using var session = new MacActivityConnection(Locate, (_, _) => Start(mode));
        var read = new CodexTurnCompletionReader(session).ReadStatusAsync(ThreadId, "turn", CancellationToken.None);
        if (mode == "unloaded")
        {
            Assert.Equal(CodexTurnStatus.NotLoaded, (await read).Status);
            return;
        }
        var failure = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => read);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain(FakeCli.Marker, failure.ToString());
        Assert.DoesNotContain("11112233", failure.ToString());
    }

    [Fact]
    public async Task InvalidSelectionAndLaunchErrorsNeverDiscloseThePathOrTryASecondCli()
    {
        int starts = 0;
        await using var session = new MacActivityConnection(
            path => path is null ? Locate(null) : new(CliSource.Override, null, false, false),
            (path, _) =>
            {
                starts++;
                throw new IOException(path);
            });
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ProbeAsync(session));
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain(FakeCli.Marker, failure.ToString());
        session.SelectExecutable(Selected);
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => ProbeAsync(session));
        Assert.DoesNotContain(Selected, missing.ToString());
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task ShutdownCancelsAllPendingRequestsAndDrainsOneChildOnce()
    {
        await using var session = new MacActivityConnection(Locate, (_, _) => Start("hold"));
        using var child = await ChildAsync(session);
        var titles = new CodexSessionMetadataReader(session).ReadAsync([ThreadId], CancellationToken.None);
        var status = new CodexTurnCompletionReader(session).ReadStatusAsync(ThreadId, "turn", CancellationToken.None);
        Assert.Equal(2, (await ProbeAsync(session)).GetProperty("pending").GetInt32());
        await Task.WhenAll(session.DisposeAsync().AsTask(), session.DisposeAsync().AsTask()).WaitAsync(Deadline);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => titles);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => status);
        await child.WaitForExitAsync().WaitAsync(Deadline);
    }

    [Fact]
    public async Task TrustChecksShareStartupButReleaseTheProcessBeforeTheNextPeriodicCheck()
    {
        await using var session = new MacActivityConnection(Locate, (_, _) => Start());
        using var first = await ChildAsync(session);
        Assert.Equal(first.Id, (await ProbeAsync(session)).GetProperty("pid").GetInt32());
        await first.WaitForExitAsync().WaitAsync(Deadline);
        using var second = await ChildAsync(session);
        await new CodexReadStateReader(session).ReadAsync([ThreadId], CancellationToken.None);
        Assert.Equal(second.Id, (await ProbeAsync(session)).GetProperty("pid").GetInt32());
        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.False(second.HasExited);
    }

    [Fact]
    public async Task IdleProcessClosesAndARequestCanReopenIt()
    {
        int starts = 0;
        await using var session = new MacActivityConnection(Locate, (_, _) =>
        {
            starts++;
            return Start();
        }, idleTimeout: TimeSpan.FromMilliseconds(500));
        using var first = await ChildAsync(session);
        await first.WaitForExitAsync().WaitAsync(Deadline);
        Assert.Equal(1, starts);
        await ProbeAsync(session);
        Assert.Equal(2, starts);
    }
}
