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
            await Assert.ThrowsAsync<IOException>(() => handoff);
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
        await Assert.ThrowsAnyAsync<IOException>(() => handoff);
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
