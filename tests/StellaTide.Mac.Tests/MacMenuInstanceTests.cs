using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac.Tests;

public sealed class MacMenuInstanceTests
{
    private readonly string _name = "StellaTide.Menu.Tests." + Guid.NewGuid().ToString("N");

    private Mutex? Open(Guid? relaunch = null, bool olderMenu = false) =>
        MacMenuInstance.TryOpen(relaunch, _name, () => olderMenu);

    [Fact]
    public async Task ConcurrentOrdinaryLaunchesLeaveExactlyOneMenuUntilExit()
    {
        var attempts = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => Open())));
        try
        {
            Assert.Single(attempts.OfType<Mutex>());
            Assert.Null(Open());
        }
        finally
        {
            foreach (var attempt in attempts) attempt?.Dispose();
        }
        using var next = Open();
        Assert.NotNull(next);
    }

    [Fact]
    public void ARunningOlderBuildBlocksAnOrdinaryLaunchEvenWithoutALease()
    {
        Assert.Null(Open(olderMenu: true));
        Assert.Throws<IOException>(() => MacMenuInstance.TryOpen(null, _name, () => throw new IOException()));
        using var next = Open();
        Assert.NotNull(next);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task OnlyAnAcceptedCandidateTakesOverWithoutAnOpeningForAThirdMenu(bool accept, bool legacy)
    {
        const string app = "/Applications/StellaTide.app";
        var executable = Path.Combine(app, "Contents", "MacOS", "StellaTide");
        var version = new Version(0, 5, 1);
        using var original = legacy ? null : Open();
        if (!legacy) Assert.NotNull(original);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        Guid? id = null;
        var handoff = MacRelaunch.WaitForStartAsync(app, version, (_, argument, _) =>
        {
            id = MacRelaunch.Parse([argument]);
            return Task.CompletedTask;
        }, () =>
        {
            if (!accept) throw new IOException("Installation changed.");
        }, deadline.Token);
        Assert.NotNull(id);
        using var candidate = Open(id, olderMenu: true);
        Assert.NotNull(candidate);
        Assert.Null(Open());
        var confirmation = MacRelaunch.ConfirmAsync(id.Value, executable, version, deadline.Token);
        if (accept)
        {
            await Task.WhenAll(handoff, confirmation);
            original?.Dispose();
            Assert.Null(Open());
        }
        else
        {
            await Assert.ThrowsAnyAsync<IOException>(() => handoff);
            await Assert.ThrowsAnyAsync<IOException>(() => confirmation);
            candidate.Dispose();
            Assert.Null(Open(olderMenu: legacy));
        }
        original?.Dispose();
        candidate.Dispose();
        using var next = Open();
        Assert.NotNull(next);
    }

    [Fact]
    public async Task AnUnconnectedRelaunchIdCannotTakeOverTheOriginalMenu()
    {
        using var original = Open();
        Assert.NotNull(original);
        var id = Guid.NewGuid();
        using var candidate = Open(id);
        Assert.NotNull(candidate);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var confirmation = MacRelaunch.ConfirmAsync(id, "/Applications/StellaTide.app/Contents/MacOS/StellaTide",
            new Version(0, 5, 1), deadline.Token);
        Assert.False(confirmation.IsCompleted);
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => confirmation);
        candidate.Dispose();
        Assert.Null(Open());
    }
}
