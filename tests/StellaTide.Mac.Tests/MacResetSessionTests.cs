using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using StellaTide.Application;
using StellaTide.Diagnostics;
using StellaTide.Infrastructure.Codex;
using StellaTide.Mac.Infrastructure;
using StellaTide.MacCheck;
using StellaTide.MacCheck.Tests;

namespace StellaTide.Mac.Tests;

public sealed class MacResetSessionTests
{
    private const string Consume = "account/rateLimitResetCredit/consume";
    private const string Card = "card-" + FakeCli.Marker;
    private const string Automatic = "/synthetic/automatic/codex";
    private const string Selected = "/synthetic/selected/codex";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    private static CliLocation Locate(string? path) =>
        new(path is null ? CliSource.Path : CliSource.Override, path ?? Automatic, path is null, false);

    private static ProcessStartInfo Start(string argument, string scenario = "reset-success") =>
        FakeCli.Launch(argument == "--version" ? "version" : scenario);

    private static MacResetSession Create(MacUsageProvider provider) =>
        Assert.IsType<MacResetSession>(provider.CreateResetSession());

    private static object Parameters(bool next = false) =>
        next ? new { idempotencyKey = "test-operation" } : new { idempotencyKey = "test-operation", creditId = Card };

    [Fact]
    public async Task PendingSwitchToAnotherCliTakesPriorityOverAnOldProbeNotification()
    {
        var launches = new List<string>();
        var provider = new MacUsageProvider(Locate, (file, argument) =>
        {
            if (argument == "app-server") launches.Add(file);
            return Start(argument, launches.Count == 2 ? "reset-legacy-handshake" : "reset-success");
        });
        // Deliver the new selection just before the monitor receives the old probe's callback.
        provider.RateLimitsChanged += (_, change) =>
        {
            if (change is UsageAccountChangedEventArgs { RefreshInProgress: true })
                provider.SelectExecutable(Selected);
        };
        await using var monitor = new UsageMonitor(provider);
        using var timeout = new CancellationTokenSource(Deadline);
        await monitor.StartAsync(timeout.Token);
        await monitor.RefreshAsync(timeout.Token);
        await monitor.RefreshAfterCurrentAsync(timeout.Token);
        Assert.Equal([Automatic, Automatic, Selected, Selected], launches);
        Assert.False(monitor.IsAccountPending);
    }

    [Fact]
    public async Task RetiredOrdinaryProbeIgnoresLaterNotificationsEvenBeforeThePipeCloses()
    {
        using var timeout = new CancellationTokenSource(Deadline);
        var name = MacRelaunch.PipeName(Guid.NewGuid());
        using var signal = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var rpc = new JsonRpcConnection();
        var retired = 0;
        var delivered = 0;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rpc.NotificationReceived += (_, method) =>
        {
            if (method == "account/updated" && ++delivered == 2) received.TrySetResult();
        };
        var report = CheckReport.For(Locate(null), Program.VersionNumber);
        var reading = await CodexProbe.ReadQuotaAsync(rpc, report, FakeCli.Launch("reset-watch", name),
            timeout.Token, accountChanged: () => retired++);
        Assert.Equal(CheckResult.Ready, reading.Report.Result);
        await signal.WaitForConnectionAsync(timeout.Token);
        await signal.ReadExactlyAsync(new byte[sizeof(int)], timeout.Token);
        signal.WriteByte(1);
        signal.Flush();
        await received.Task.WaitAsync(timeout.Token);
        Assert.Equal(0, retired);
    }

    [Theory]
    [InlineData("reset-success", "reset")]
    [InlineData("reset-count", "reset")]
    [InlineData("reset-no-credit", "noCredit")]
    [InlineData("reset-already", "alreadyRedeemed")]
    [InlineData("reset-nothing", "nothingToReset")]
    public async Task OneWriteUsesOnlyItsOwnFreshConnection(string scenario, string outcome)
    {
        var starts = new List<(string, string)>();
        await using var provider = new MacUsageProvider(Locate, (file, argument) =>
        {
            starts.Add((file, argument));
            return Start(argument, scenario);
        });
        provider.SelectExecutable(Selected);
        using var timeout = new CancellationTokenSource(Deadline);
        var first = await provider.ReadUsageAsync(timeout.Token);
        Assert.Null(first.RateLimits.ResetCredits);
        Assert.Equal(1, first.ReadOnlyDetails!.Resets!.Count);
        await using var session = Create(provider);
        Assert.Equal([(Selected, "--version"), (Selected, "app-server")], starts);
        int writes = 0;
        var next = scenario == "reset-count";
        Task<JsonElement> Send() => session.RequestGuardedAsync(Consume, Parameters(next), () => writes++, timeout.Token);
        await Assert.ThrowsAsync<ResetAccountChangedException>(Send);
        var fresh = await session.ReadUsageAsync(timeout.Token);
        Assert.Equal(first.RateLimits.AccountKey, fresh.ResetSource!.AccountKey);
        if (next) Assert.Null(fresh.ResetSource.ResetCredits!.Credits);
        else Assert.Equal(Card, Assert.Single(fresh.ResetSource.ResetCredits!.Credits!).Id);
        foreach (var value in new[] { JsonSerializer.Serialize(fresh), fresh.ToString(), provider.LastReport!.ToJson() })
            Assert.DoesNotContain(FakeCli.Marker, value);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReadUsageAsync(timeout.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.RequestGuardedAsync("turn/start", Parameters(), () => writes++, timeout.Token));
        Assert.Equal(outcome, (await Send()).GetProperty("outcome").GetString());
        await Assert.ThrowsAsync<ResetAccountChangedException>(Send);
        Assert.Equal(1, writes);
        Assert.Equal([(Selected, "--version"), (Selected, "app-server"), (Selected, "app-server")], starts);
    }

    [Theory]
    [InlineData("reset-no-account")]
    [InlineData("reset-other-account")]
    [InlineData("reset-switch")]
    [InlineData("network")]
    public async Task MissingChangedOrFailedPreflightNeverAllowsAWrite(string scenario)
    {
        var mode = "reset-success";
        await using var provider = new MacUsageProvider(Locate, (_, argument) => Start(argument, mode));
        using var timeout = new CancellationTokenSource(Deadline);
        var initial = await provider.ReadUsageAsync(timeout.Token);
        await using var session = Create(provider);
        mode = scenario;
        if (mode == "network") await Assert.ThrowsAsync<IOException>(() => session.ReadUsageAsync(timeout.Token));
        else if (mode == "reset-switch")
            await Assert.ThrowsAsync<ResetAccountChangedException>(() => session.ReadUsageAsync(timeout.Token));
        else
            Assert.NotEqual(initial.RateLimits.AccountKey, (await session.ReadUsageAsync(timeout.Token)).RateLimits.AccountKey);
        mode = "reset-success";
        Assert.Equal(initial.RateLimits.AccountKey, (await provider.ReadUsageAsync(timeout.Token)).RateLimits.AccountKey);
        int writes = 0;
        await Assert.ThrowsAsync<ResetAccountChangedException>(() =>
            session.RequestGuardedAsync(Consume, Parameters(), () => writes++, timeout.Token));
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData("reset-partial")]
    [InlineData("reset-bad-duration")]
    [InlineData("reset-bad-time")]
    [InlineData("reset-overflow")]
    public async Task SameAccountWithPartialQuotaCannotAuthorizeAWrite(string variant)
    {
        var scenario = "reset-success";
        await using var provider = new MacUsageProvider(Locate, (_, argument) => Start(argument, scenario));
        using var timeout = new CancellationTokenSource(Deadline);
        var initial = await provider.ReadUsageAsync(timeout.Token);
        await using var session = Create(provider);
        scenario = variant;
        var fresh = await session.ReadUsageAsync(timeout.Token);
        Assert.Equal(initial.RateLimits.AccountKey, fresh.RateLimits.AccountKey);
        Assert.Equal(80, Assert.Single(fresh.GeneralWindows, window => window.WindowDurationMinutes == 300).RemainingPercent);
        Assert.Equal(CheckResult.InvalidReply, provider.LastReport!.Result);
        Assert.Null(fresh.ResetLimits.ResetCredits);
        Assert.Null(fresh.ReadOnlyDetails?.Resets);
        int writes = 0;
        await Assert.ThrowsAsync<ResetAccountChangedException>(() =>
            session.RequestGuardedAsync(Consume, Parameters(), () => writes++, timeout.Token));
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("automatic")]
    public async Task ChangingCliAndSwitchingBackInvalidatesThePreflight(string mode)
    {
        var path = Automatic;
        await using var provider = new MacUsageProvider(_ => Locate(path), (_, argument) => Start(argument));
        using var timeout = new CancellationTokenSource(Deadline);
        await using var session = Create(provider);
        var initial = await session.ReadUsageAsync(timeout.Token);
        if (mode == "manual")
        {
            provider.SelectExecutable(Selected);
            provider.SelectExecutable(null);
        }
        else
        {
            path = Selected;
            await provider.ReadUsageAsync(timeout.Token);
            path = Automatic;
        }
        var current = await provider.ReadUsageAsync(timeout.Token);
        Assert.Equal(initial.RateLimits.AccountKey, current.RateLimits.AccountKey);
        int writes = 0;
        await Assert.ThrowsAsync<ResetAccountChangedException>(() =>
            session.RequestGuardedAsync(Consume, Parameters(), () => writes++, timeout.Token));
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("disconnect")]
    [InlineData("cancel")]
    [InlineData("dispose")]
    [InlineData("newer")]
    public async Task RechecksTheLivePreflightAfterSerializationAndBeforeTheWrite(string mode)
    {
        var name = MacRelaunch.PipeName(Guid.NewGuid());
        using var signal = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        int starts = 0;
        var provider = new MacUsageProvider(Locate, (_, argument) =>
        {
            if (argument == "--version") return FakeCli.Launch("version");
            var number = Interlocked.Increment(ref starts);
            return number == 2 ? FakeCli.Launch("reset-watch", name)
                : FakeCli.Launch(number == 3 && mode == "newer" ? "reset-removed" : "reset-success");
        });
        int changes = 0;
        provider.RateLimitsChanged += (_, args) =>
        {
            if (args is UsageAccountChangedEventArgs) Interlocked.Increment(ref changes);
        };
        await using var monitor = new UsageMonitor(provider);
        using var timeout = new CancellationTokenSource(Deadline);
        await monitor.StartAsync(timeout.Token);
        var original = monitor.AccountGeneration;
        var account = monitor.AccountKey;
        await using var session = Assert.IsType<MacResetSession>(monitor.CreateResetSession());
        Assert.NotNull(await monitor.ReadForResetAsync(session, timeout.Token));
        Assert.Same(original, monitor.AccountGeneration);
        await signal.WaitForConnectionAsync(timeout.Token);
        var bytes = new byte[sizeof(int)];
        await signal.ReadExactlyAsync(bytes, timeout.Token);
        using var child = Process.GetProcessById(BitConverter.ToInt32(bytes));
        if (mode == "dispose")
        {
            await session.DisposeAsync().AsTask().WaitAsync(timeout.Token);
            await child.WaitForExitAsync(timeout.Token);
            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                session.RequestGuardedAsync(Consume, Parameters(), () => Assert.Fail(), timeout.Token));
            return;
        }

        using var resume = new ManualResetEventSlim();
        var serializing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        int writes = 0;
        var write = session.RequestGuardedAsync(Consume, new PausedParameters(() =>
        {
            serializing.TrySetResult();
            if (!resume.Wait(Deadline)) throw new TimeoutException();
        }), () => writes++, cancel.Token);
        try
        {
            await serializing.Task.WaitAsync(timeout.Token);
            if (mode == "cancel") await cancel.CancelAsync();
            else if (mode == "newer")
            {
                await monitor.RefreshAfterCurrentAsync(timeout.Token);
                Assert.Same(original, monitor.AccountGeneration);
            }
            else if (mode == "disconnect")
            {
                signal.WriteByte(0);
                signal.Flush();
                await child.WaitForExitAsync(timeout.Token);
            }
            else
            {
                var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                monitor.SnapshotUpdated += _ =>
                {
                    if (Volatile.Read(ref changes) == 2) refreshed.TrySetResult();
                };
                signal.WriteByte(1);
                signal.Flush();
                await refreshed.Task.WaitAsync(timeout.Token);
                Assert.Equal(account, monitor.AccountKey);
                Assert.NotSame(original, monitor.AccountGeneration);
            }
        }
        finally { resume.Set(); }
        if (mode == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(Deadline));
        else await Assert.ThrowsAsync<ResetAccountChangedException>(() => write.WaitAsync(Deadline));
        Assert.Equal(0, writes);
        // The replacement read may have started before the second notification.
        if (mode == "switch") Assert.InRange(starts, 3, 4);
        else if (mode == "newer") Assert.Equal(3, starts);
        else Assert.Equal(2, starts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinalGuardCanVetoWithoutCancellingTheTransportToken(bool revoked)
    {
        await using var provider = new MacUsageProvider(Locate, (_, argument) => Start(argument));
        using var timeout = new CancellationTokenSource(Deadline);
        await using var session = Create(provider);
        await session.ReadUsageAsync(timeout.Token);
        void Veto()
        {
            if (revoked) throw new OperationCanceledException();
            throw new ResetAccountChangedException();
        }
        var error = await Record.ExceptionAsync(() =>
            session.RequestGuardedAsync(Consume, Parameters(), Veto, timeout.Token));
        if (revoked) Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.IsType<ResetAccountChangedException>(error);
        Assert.False(timeout.IsCancellationRequested);
        await Assert.ThrowsAsync<ResetAccountChangedException>(() =>
            session.RequestGuardedAsync(Consume, Parameters(), () => Assert.Fail(), timeout.Token));
    }

    [Theory]
    [InlineData("reset-error")]
    [InlineData("reset-disconnect")]
    public async Task AFailureAfterTheWriteDoesNotExposeTheReplyOrReconnect(string scenario)
    {
        int starts = 0;
        await using var provider = new MacUsageProvider(Locate, (_, argument) =>
        {
            if (argument == "app-server") starts++;
            return Start(argument, scenario);
        });
        using var timeout = new CancellationTokenSource(Deadline);
        await using var session = Create(provider);
        await session.ReadUsageAsync(timeout.Token);
        int writes = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.RequestGuardedAsync(Consume, Parameters(), () => writes++, timeout.Token));
        Assert.DoesNotContain(FakeCli.Marker, error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(1, writes);
        Assert.Equal(1, starts);
        Assert.Equal(CheckResult.Ready, provider.LastReport!.Result);
    }

    private sealed class PausedParameters(Action pause)
    {
        [JsonPropertyName("creditId")] public string CreditId { get; } = Card;
        [JsonPropertyName("idempotencyKey")]
        public string Key
        {
            get
            {
                pause();
                return "test-operation";
            }
        }
    }
}
