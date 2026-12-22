using StellaTide.Application.Updates;
using StellaTide.Mac.Infrastructure;
using StellaTide.MacCheck;

namespace StellaTide.Mac.Tests;

public sealed class MacUpdateInstallerTests
{
    private sealed class Exchange : IBundleSwap
    {
        internal readonly List<string> Calls = [];
        internal bool LoseIdentity { get; init; }
        internal bool FailSwap { get; init; }
        internal bool FailCleanup { get; init; }
        public string StagedApp => Path.Combine("temporary", "StellaTide.app");
        public bool RecoveryRequired { get; private set; }
        public void Swap()
        {
            Calls.Add("swap");
            if (FailSwap) throw new IOException();
            RecoveryRequired = true;
        }
        public void Complete()
        {
            Calls.Add("complete");
            if (FailCleanup) throw new IOException();
            RecoveryRequired = false;
        }
        public void Rollback()
        {
            Calls.Add("restore");
            if (LoseIdentity) throw new IOException();
            RecoveryRequired = false;
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task NeverInstallsAnOlderOrForeignPackage()
    {
        static UpdateRelease Preview(Version version) => new(version, "", 50, new string('0', 64),
            new Uri($"https://github.com/XingHaiHuShen/StellaTide/releases/download/mac-v{version}/{MacGitHubUpdates.Package(version)}"));
        var newer = Preview(new Version(0, CheckReport.VersionNumber.Minor + 1, 0));
        foreach (var offer in new[] { Preview(new(0, 0, 0)), Preview(CheckReport.VersionNumber),
            newer with { DownloadUri = new Uri("https://example.invalid/wrong.zip") } })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                MacUpdateInstaller.InstallAsync(offer, "unused", CancellationToken.None));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeepsThePreviousAppUntilTheCandidateIsResponsive(bool cleanupError)
    {
        using var exchange = new Exchange { FailCleanup = cleanupError };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var install = MacUpdateInstaller.ApplyAsync(exchange, () => exchange.Calls.Add("verify"), () =>
        {
            exchange.Calls.Add("launch");
            return ready.Task;
        }, CancellationToken.None);
        Assert.Equal(["verify", "swap", "launch"], exchange.Calls);
        Assert.True(exchange.RecoveryRequired);
        ready.SetResult();
        Assert.Equal(UpdateStage.Installed, (await install).Stage);
        Assert.Equal(["verify", "swap", "launch", "complete"], exchange.Calls);
        Assert.Equal(cleanupError, exchange.RecoveryRequired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidBundleIsNeverOfferedAsAManualUpdate(bool afterSwap)
    {
        using var exchange = new Exchange();
        var result = await MacUpdateInstaller.ApplyAsync(exchange, () =>
        {
            if (!afterSwap) throw new InvalidDataException();
        }, () => throw new InvalidDataException(), CancellationToken.None);
        Assert.Equal(UpdateStage.VerificationFailed, result.Stage);
        Assert.Null(result.RecoveryFolder);
        Assert.False(exchange.RecoveryRequired);
        if (afterSwap) Assert.Equal(["swap", "restore"], exchange.Calls);
        else Assert.Empty(exchange.Calls);
    }

    [Fact]
    public async Task UnsupportedSwapNeverTriesADeleteAndReplaceFallback()
    {
        using var exchange = new Exchange { FailSwap = true };
        var result = await MacUpdateInstaller.ApplyAsync(exchange, () => { },
            () => throw new InvalidDataException(), CancellationToken.None);
        Assert.Equal(UpdateStage.ManualInstall, result.Stage);
        Assert.Equal(InstallIssue.Preparation, result.Issue);
        Assert.Equal(["swap"], exchange.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedLaunchRestoresTheOldBundleOrPreservesTheRecoveryDirectory(bool lostIdentity)
    {
        using var exchange = new Exchange { LoseIdentity = lostIdentity };
        var result = await MacUpdateInstaller.ApplyAsync(exchange, () => { },
            () => Task.FromException(new IOException("simulated launch refusal")), CancellationToken.None);
        Assert.Equal(["swap", "restore"], exchange.Calls);
        Assert.Equal(lostIdentity ? UpdateStage.RecoveryRequired : UpdateStage.ManualInstall, result.Stage);
        Assert.Equal(lostIdentity ? "temporary" : null, result.RecoveryFolder);
        Assert.Equal(lostIdentity, exchange.RecoveryRequired);
        Assert.Equal(InstallIssue.Launch, result.Issue);
    }

    [Fact]
    public async Task ExpiredLaunchDeadlineOffersFinderOnlyAfterRollback()
    {
        using var exchange = new Exchange();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var install = MacUpdateInstaller.ApplyAsync(exchange, () => { }, () =>
            MacRelaunch.WaitForStartAsync("/Applications/StellaTide.app", new(0, 3, 0),
                (_, _, _) => Task.CompletedTask, () => Assert.Fail("Unexpected handoff."), deadline.Token),
            CancellationToken.None);
        Assert.True(exchange.RecoveryRequired);
        deadline.Cancel();
        Assert.Equal(new InstallResult(UpdateStage.ManualInstall, Issue: InstallIssue.Launch), await install);
        Assert.False(exchange.RecoveryRequired);
        Assert.Equal(["swap", "restore"], exchange.Calls);
    }

    [Fact]
    public async Task ShutdownAfterSwapRollsBackBeforeCancellationCompletes()
    {
        using var exchange = new Exchange();
        using var stop = new CancellationTokenSource();
        var install = MacUpdateInstaller.ApplyAsync(exchange, () => { },
            () => Task.Delay(Timeout.InfiniteTimeSpan, stop.Token), stop.Token);
        Assert.True(exchange.RecoveryRequired);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => install);
        Assert.False(exchange.RecoveryRequired);
        Assert.Equal(["swap", "restore"], exchange.Calls);
    }
}
