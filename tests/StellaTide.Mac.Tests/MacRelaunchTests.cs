using System.IO.Pipes;
using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Tests;

public sealed class MacRelaunchTests
{
    private const string Bundle = "/Applications/星汐 test/StellaTide.app";
    private static readonly string Executable = Path.Combine(Bundle, "Contents", "MacOS", "StellaTide");
    private static readonly Version Version = new(0, 4, 2);

    [Fact]
    public void OnlyAcceptsAnOpaqueIdAndPreservesOrdinaryLaunchArguments()
    {
        var id = Guid.NewGuid();
        var argument = $"--stellatide-relaunch={id:N}";
        Assert.Null(MacRelaunch.Parse([]));
        Assert.Null(MacRelaunch.Parse(["-DisableUpdateCheckOnLaunch", "1"]));
        Assert.Equal(id, MacRelaunch.Parse(["-psn_0_123", argument]));
        Assert.Throws<InvalidDataException>(() => MacRelaunch.Parse([argument, argument]));
        Assert.Throws<InvalidDataException>(() => MacRelaunch.Parse(["--stellatide-relaunch=../../example"]));
        Assert.Throws<InvalidDataException>(() => MacRelaunch.Parse([$"--stellatide-relaunch={Guid.Empty:N}"]));
        Assert.Equal("Contents/MacOS/StellaTide", MacBundleVerifier.Executable);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task OnlyAnUnchangedInstallationWithTheExpectedPathAndVersionIsAcknowledged(
        bool translocated, bool old, bool moved)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? child = null;
        int verifications = 0;

        async Task CandidateAsync(Guid id)
        {
            await firstFrame.Task.WaitAsync(deadline.Token);
            await MacRelaunch.ConfirmAsync(id, translocated ? "/AppTranslocation" + Executable : Executable,
                old ? new(0, 4, 1) : Version, deadline.Token);
        }

        var handoff = MacRelaunch.WaitForStartAsync(Bundle, Version, (path, argument, _) =>
        {
            Assert.Equal(Bundle, path);
            Assert.DoesNotContain('/', argument);
            child = CandidateAsync(MacRelaunch.Parse([argument])!.Value);
            return Task.CompletedTask;
        }, () =>
        {
            verifications++;
            if (moved) throw new IOException("Installation moved while waiting for launch.");
        }, deadline.Token);
        Assert.False(handoff.IsCompleted);
        firstFrame.SetResult();
        if (translocated || old || moved)
        {
            var failure = await Assert.ThrowsAsync<MacRelaunchException>(() => handoff);
            Assert.Equal(InstallIssue.Identity, failure.Issue);
            await Assert.ThrowsAnyAsync<IOException>(() => child!);
        }
        else
        {
            await handoff;
            await child!;
        }
        Assert.Equal(translocated || old ? 0 : 1, verifications);
    }

    [Fact]
    public async Task CommitWaitsForTheEventLoopAndDelegatesAnyGrantWarningToTheWinner()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? child = null;
        bool transferred = false;
        var server = MacRelaunch.WaitForStartAsync(Bundle, Version, (_, argument, _) =>
        {
            var id = MacRelaunch.Parse([argument])!.Value;
            child = MacRelaunch.ConfirmAsync(id, Executable, Version, deadline.Token, token =>
            {
                checking.SetResult();
                return ready.Task.WaitAsync(token);
            });
            return Task.CompletedTask;
        }, () => { }, deadline.Token, transfer: () => transferred = true);
        await checking.Task.WaitAsync(deadline.Token);
        Assert.False(server.IsCompleted);
        Assert.False(transferred);
        ready.SetResult();
        await server;
        Assert.True(transferred);
        Assert.True(await child!);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    public async Task OnlyAnExplicitAcceptCanBypassTheReadinessProbeForAnExistingInstaller(byte decision, bool accepted)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var id = Guid.NewGuid();
        using var server = new NamedPipeServerStream(MacRelaunch.PipeName(id), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var candidate = MacRelaunch.ConfirmAsync(id, Executable, Version, deadline.Token);
        await server.WaitForConnectionAsync(deadline.Token);
        await server.ReadExactlyAsync(new byte[32], deadline.Token);
        await server.WriteAsync(new[] { decision }, deadline.Token);
        if (accepted) Assert.False(await candidate);
        else await Assert.ThrowsAsync<IOException>(() => candidate);
    }

    [Fact]
    public void AnOrdinaryQuitOrAnOldInstallerDoesNotWaitForAReadinessRequest()
    {
        var decision = new MacRelaunchDecision();
        Assert.False(decision.DeferQuit());
        Assert.False(decision.Finish());
        Assert.False(decision.DeferQuit());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task QuitDuringTransferWaitsForTheFinalDecision(bool accept, bool quit)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var decision = new MacRelaunchDecision();
        Task<bool>? candidate = null;
        var installer = MacRelaunch.WaitForStartAsync(Bundle, Version, (_, argument, _) =>
        {
            var id = MacRelaunch.Parse([argument])!.Value;
            candidate = MacRelaunch.ConfirmAsync(id, Executable, Version, deadline.Token, token =>
            {
                decision.MarkReady();
                return decision.Ready.WaitAsync(token);
            });
            return Task.CompletedTask;
        }, () => { }, deadline.Token, transfer: () =>
        {
            if (quit) Assert.True(decision.DeferQuit());
            if (!accept) throw new IOException("Installation changed.");
            return false;
        });

        if (accept)
        {
            await installer;
            Assert.False(await candidate!);
        }
        else
        {
            await Assert.ThrowsAsync<MacRelaunchException>(() => installer);
            await Assert.ThrowsAnyAsync<IOException>(() => candidate!);
        }
        Assert.Equal(quit, decision.Finish());
        Assert.False(decision.DeferQuit());
    }

    [Fact]
    public async Task ExitingDuringStartupCannotCommitAnIncompleteHandshake()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Guid id = default;
        var handoff = MacRelaunch.WaitForStartAsync(Bundle, Version, (_, argument, _) =>
        {
            id = MacRelaunch.Parse([argument])!.Value;
            return Task.CompletedTask;
        }, () => Assert.Fail("Incomplete launch must never reach the commit point."), deadline.Token);
        using (var candidate = new NamedPipeClientStream(".", MacRelaunch.PipeName(id), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await candidate.ConnectAsync(deadline.Token);
            await candidate.WriteAsync(new byte[2], deadline.Token);
        }
        var failure = await Assert.ThrowsAsync<MacRelaunchException>(() => handoff);
        Assert.Equal(InstallIssue.Connection, failure.Issue);
    }

    [Fact]
    public async Task LaunchFailureDiscardsTheCommandAndSocketDetails()
    {
        var failure = await Assert.ThrowsAsync<MacRelaunchException>(() =>
            MacRelaunch.WaitForStartAsync(Bundle, Version,
                (path, argument, _) => throw new IOException($"Could not open {path} {argument}"),
                () => Assert.Fail("No app launched."), CancellationToken.None));
        Assert.Equal(InstallIssue.Launch, failure.Issue);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain(Bundle, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("--stellatide-relaunch", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LauncherSuccessAloneCannotApproveAnUpdate()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var handoff = MacRelaunch.WaitForStartAsync(Bundle, Version, (_, _, _) => Task.CompletedTask,
            () => Assert.Fail("No candidate connected."), deadline.Token);
        Assert.False(handoff.IsCompleted);
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handoff);
    }
}
