using StellaTide.Application.Updates;
using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Infrastructure.AppKit;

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
    public void DistinguishesAppTranslocationFromARegularInstallAndOtherUnsupportedPaths()
    {
        const string executable = "/StellaTide.app/Contents/MacOS/StellaTide";
        Assert.Equal(InstallIssue.None, MacBundleVerifier.CheckLocation("/Applications" + executable));
        Assert.Equal(InstallIssue.None, MacBundleVerifier.CheckLocation("/移动/AppTranslocation test" + executable));
        Assert.Equal(InstallIssue.Translocated,
            MacBundleVerifier.CheckLocation("/private/var/folders/test/AppTranslocation/example/d" + executable));
        Assert.Equal(InstallIssue.Translocated,
            MacBundleVerifier.CheckLocation("/test/apptranslocation/example/d/StellaTide 2.app/Contents/MacOS/StellaTide"));
        foreach (var path in new[] { null, "", "relative" + executable, "/a/.." + executable, "/a/." + executable,
            "/a/" + executable, "/a\0" + executable, "/Applications/StellaTide.app", "/StellaTide 2.app/Contents/MacOS/StellaTide" })
            Assert.Equal(InstallIssue.Location, MacBundleVerifier.CheckLocation(path));
    }

    private static UpdateRelease Release(Version version) => new(version, "", 50, new string('0', 64),
        new Uri($"https://github.com/XingHaiHuShen/StellaTide/releases/download/mac-v{version}/{MacGitHubUpdates.Package(version)}"));

    [Fact]
    public async Task NeverInstallsOrOffersAnOlderOrForeignPackage()
    {
        var newer = Release(MacUpdaterTests.Newer);
        foreach (var offer in new[] { Release(new(0, 0, 0)), Release(Program.VersionNumber),
            newer with { DownloadUri = new Uri("https://example.invalid/wrong.zip") } })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                MacUpdateInstaller.InstallAsync(offer, "unused", CancellationToken.None));
            Assert.Throws<InvalidDataException>(() =>
                MacUpdateInstaller.PrepareForFinder(offer, "unused", InstallIssue.Translocated, CancellationToken.None));
        }
    }

    [Fact]
    public void ManualRecoveryRechecksTheZipEvenAfterRollback()
    {
        var release = Release(MacUpdaterTests.Newer);
        Assert.True(release.Version > Program.VersionNumber);
        MacGitHubUpdates.ValidateSource(release);
        var folder = Directory.CreateTempSubdirectory("stellatide-finder-");
        try
        {
            var zip = Path.Combine(folder.FullName, MacGitHubUpdates.Package(release.Version));
            File.WriteAllBytes(zip, new byte[release.Size]);
            // Require the archive check itself to fail, not an earlier version or URL check.
            var invalidZip = Assert.Throws<InvalidDataException>(() =>
                MacUpdateArchive.VerifyDownload(zip, release, CancellationToken.None));
            foreach (var issue in new[] { InstallIssue.Location, InstallIssue.Translocated, InstallIssue.Preparation,
                InstallIssue.Launch, InstallIssue.LaunchTimeout, InstallIssue.Connection, InstallIssue.Identity })
            {
                var failure = Assert.Throws<InvalidDataException>(() =>
                    MacUpdateInstaller.PrepareForFinder(release, zip, issue, CancellationToken.None));
                Assert.Equal(invalidZip.Message, failure.Message);
            }
            Assert.Equal(zip, Assert.Single(Directory.EnumerateFileSystemEntries(folder.FullName)));
        }
        finally { folder.Delete(recursive: true); }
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
        Assert.Equal(lostIdentity ? InstallIssue.Rollback : InstallIssue.Launch, result.Issue);
    }

    [Fact]
    public async Task CandidateClosingAfterIdentityCannotCommitOrReceiveTheResetLease()
    {
        using var exchange = new Exchange();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var candidateLifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var version = new Version(0, 6, 0);
        Task? candidate = null;
        Task Launch(string app, string argument, CancellationToken _)
        {
            var id = MacRelaunch.Parse([argument])!.Value;
            candidate = MacRelaunch.ConfirmAsync(id, Path.Combine(app, "Contents", "MacOS", "StellaTide"),
                version, candidateLifetime.Token);
            return Task.CompletedTask;
        }

        var result = await MacUpdateInstaller.ApplyAsync(exchange, () => { }, () =>
            MacRelaunch.WaitForStartAsync("/Applications/StellaTide.app", version, Launch,
                candidateLifetime.Cancel, deadline.Token, transfer: () =>
                {
                    exchange.Calls.Add("transfer");
                    return false;
                }), deadline.Token);
        Assert.Equal(new InstallResult(UpdateStage.ManualInstall, Issue: InstallIssue.Connection), result);
        Assert.Equal(["swap", "restore"], exchange.Calls);
        Assert.NotNull(candidate);
        Assert.True(await Record.ExceptionAsync(() => candidate) is OperationCanceledException or IOException);
    }

    [Fact]
    public async Task TranslocatedCandidateCannotTakeOverAnInstalledCopy()
    {
        using var exchange = new Exchange();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var version = new Version(0, 4, 0);
        Task? candidate = null;
        Task Launch(string app, string argument, CancellationToken _)
        {
            var id = MacRelaunch.Parse([argument])!.Value;
            candidate = MacRelaunch.ConfirmAsync(id,
                "/private/var/test/AppTranslocation/random/d/" + Path.GetFileName(app) + "/" + MacBundleVerifier.Executable,
                version, deadline.Token);
            return Task.CompletedTask;
        }

        var result = await MacUpdateInstaller.ApplyAsync(exchange, () => { }, () =>
            MacRelaunch.WaitForStartAsync("/Applications/StellaTide.app", version, Launch,
                () => exchange.Calls.Add("transfer"), deadline.Token), deadline.Token);
        Assert.Equal(new InstallResult(UpdateStage.ManualInstall, Issue: InstallIssue.Identity), result);
        Assert.Equal(["swap", "restore"], exchange.Calls);
        await Assert.ThrowsAnyAsync<IOException>(() => candidate!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutReportsWhetherTheSystemLauncherReturnedBeforeRollback(bool launcherReturned)
    {
        using var exchange = new Exchange();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await MacUpdateInstaller.ApplyAsync(exchange, () => { }, () =>
            MacRelaunch.WaitForStartAsync("/Applications/StellaTide.app", new(0, 3, 0),
                (_, _, token) => launcherReturned ? Task.CompletedTask : Task.Delay(Timeout.InfiniteTimeSpan, token),
                () => Assert.Fail("Unexpected handoff."), deadline.Token, waitBudget: TimeSpan.FromMilliseconds(500)),
            deadline.Token);
        Assert.Equal(new InstallResult(UpdateStage.ManualInstall,
            Issue: launcherReturned ? InstallIssue.Connection : InstallIssue.LaunchTimeout), result);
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
