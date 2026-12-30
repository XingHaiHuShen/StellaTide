using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Mac.Infrastructure;
using StellaTide.MacCheck;
using StellaTide.MacCheck.Tests;
using StellaTide.Tests;

namespace StellaTide.Mac.Tests;

public sealed class MacAutomaticResetTests : IAsyncLifetime, IAsyncDisposable
{
    private static readonly DateTimeOffset Expiry = new(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("stellatide-automatic-reset-");
    private readonly ResetTestClock _clock = new(Expiry.AddMinutes(-2));
    private readonly SemaphoreSlim _changed = new(0);
    private string Folder => Path.Combine(MacBundleVerifierCheck.PhysicalPath(_home.FullName), "Resets");
    private string Trace => Path.Combine(_home.FullName, "requests.jsonl");
    private string _scenario = "reset-success";
    private int _starts;
    private UsageMonitor _monitor = null!;
    private MacResetController _controller = null!;
    private UsageSnapshot? _shown;
    private MacResetState State => _controller.State(_shown, fresh: true);
    private AutoResetState Automatic => State.Automatic!;
    private ManualResetChoice Choice => State.Choice(Assert.Single(_shown!.ResetLimits.ResetCredits!.Credits!), 1)!;

    public async Task InitializeAsync()
    {
        var files = Assert.IsType<MacResetFiles>(MacResetFiles.TryOpen(Folder));
        var provider = new MacUsageProvider(_ => new(CliSource.Path, "/synthetic/codex", true, false),
            (_, argument) =>
            {
                if (argument == "--version") return FakeCli.Launch("version");
                Interlocked.Increment(ref _starts);
                return FakeCli.Launch(_scenario, Trace);
            });
        _monitor = new UsageMonitor(provider);
        _controller = new MacResetController(_monitor, files, () => _changed.Release(), _clock);
        _monitor.SnapshotUpdated += snapshot => _shown = snapshot;
        await _monitor.StartAsync();
        Assert.True(State.Ready);
    }

    [Fact]
    public async Task InitialRoutingOnEveryConnectionDoesNotInterruptAutomaticUse()
    {
        var generation = _monitor.AccountGeneration;
        _scenario = "reset-routing";
        Enable();
        await TriggerAsync(60, RateLimitResetUseStatus.Reset);
        Assert.Same(generation, _monitor.AccountGeneration);
        Assert.Single(RequestKeys());
        Assert.Null(_clock.Due);
        Assert.Equal(3, _starts);
    }

    [Theory]
    [InlineData("reset-legacy-handshake")]
    [InlineData("reset-switch")]
    public async Task RepeatedSwitchesRecheckInPlaceAndDelayUnsentPreflights(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _scenario = scenario;
        Enable();
        foreach (var (advance, delay) in new[] { (60, 5), (5, 20) })
        {
            var before = _starts;
            _clock.Advance(advance);
            while (_clock.Due is null) await _changed.WaitAsync(timeout.Token);
            Assert.Equal(_clock.GetUtcNow().AddSeconds(delay), _clock.Due);
            Assert.Equal(before + 2, _starts); // cancelled preflight and one short-lived replacement
            Assert.False(State.Pending);
            Assert.False(File.Exists(Trace));
            _clock.FireQueuedCallback();
            Assert.False(Automatic.IsRunning);
        }
        _scenario = "reset-success";
        await TriggerAsync(20, RateLimitResetUseStatus.Reset);
        Assert.Single(RequestKeys());
        Assert.Null(_clock.Due);
    }

    [Fact]
    public async Task UnclassifiedHandshakeOnEveryConnectionStopsBeforeTheNextDelayWouldPassExpiry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _scenario = "reset-legacy-handshake";
        Enable();
        foreach (var (advance, delay) in new[] { (60, 5), (5, 20), (20, 20) })
        {
            _clock.Advance(advance);
            while (_clock.Due is null) await _changed.WaitAsync(timeout.Token);
            Assert.Equal(_clock.GetUtcNow().AddSeconds(delay), _clock.Due);
        }

        // The last replacement read finishes with 15 seconds left on the card.
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _monitor.SnapshotUpdated += _ => refreshed.TrySetResult();
        _clock.Advance(20);
        await refreshed.Task.WaitAsync(timeout.Token);
        while (State.Busy) await _changed.WaitAsync(timeout.Token);
        _controller.Recheck();
        Assert.True(Automatic.Enabled);
        Assert.Null(_clock.Due);
        _clock.FireQueuedCallback();
        Assert.False(Automatic.IsRunning);
        _clock.Advance(15);
        Assert.Equal(9, _starts); // initial read, then four pairs of preflight and replacement
        Assert.False(File.Exists(Trace));
    }

    [Fact]
    public async Task OnlyTheFinalMinuteCanStartAConsumptionAndStaleQuotaCannotRepeatIt()
    {
        Assert.False(Automatic.Enabled);
        Assert.Null(_clock.Due);
        Enable();
        Assert.Equal(Expiry.AddMinutes(-1), _clock.Due);
        _clock.Advance(59);
        _clock.FireQueuedCallback();
        Assert.False(Automatic.IsRunning);
        Assert.False(File.Exists(Trace));
        await TriggerAsync(1, RateLimitResetUseStatus.Reset);
        Assert.False(State.Pending);
        Assert.Null(Automatic.NextAttemptAt);
        await RestartAsync();
        Assert.True(Automatic.Enabled);
        Assert.Null(_clock.Due);
        _clock.FireQueuedCallback();
        Assert.False(Automatic.IsRunning);
        Assert.Single(RequestKeys());
    }

    [Fact]
    public void ADelayedTimerAtTheExpiryBoundaryCannotSubmit()
    {
        Enable();
        _clock.Advance(120);
        Assert.False(Automatic.IsRunning);
        Assert.Null(_clock.Due);
        Assert.False(File.Exists(Trace));
    }

    [Fact]
    public async Task AManualConfirmationOwnsTheSlotUntilDismissed()
    {
        Enable();
        var confirm = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manual = _controller.UseAsync(Choice, token => confirm.Task.WaitAsync(token));
        try
        {
            Assert.True(State.Busy);
            _clock.Advance(60);
            _clock.FireQueuedCallback();
            Assert.Null(_clock.Due);
            Assert.False(Automatic.IsRunning);
            Assert.False(File.Exists(Trace));
        }
        finally { confirm.TrySetResult(false); }
        Assert.Null(await manual);
        await TriggerAsync(1, RateLimitResetUseStatus.Reset);
        Assert.Single(RequestKeys());
    }

    [Fact]
    public async Task AStaleManuallyRedeemedCardCannotReturnToTheAutomaticQueueAfterRestart()
    {
        Enable();
        Assert.Equal(RateLimitResetUseStatus.Reset, await _controller.UseAsync(Choice, _ => Task.FromResult(true)));
        _clock.Advance(61);
        await RestartAsync();
        Assert.True(Automatic.Enabled);
        Assert.Null(Automatic.NextAttemptAt);
        Assert.Null(State.Choice(Assert.Single(_shown!.ResetLimits.ResetCredits!.Credits!), 1));
        _clock.FireQueuedCallback();
        Assert.False(Automatic.IsRunning);
        Assert.Single(RequestKeys());
    }

    [Fact]
    public async Task ACountOnlyPreflightCannotRedeemThePreviouslyVisibleCard()
    {
        Enable();
        _scenario = "reset-count";
        await TriggerAsync(60, RateLimitResetUseStatus.NoCredit);
        Assert.False(State.Pending);
        Assert.Null(_clock.Due);
        Assert.False(File.Exists(Trace));
    }

    [Fact]
    public async Task ACountOnlyResetRetainsALateWindowAcrossRestart()
    {
        _scenario = "reset-count";
        await _monitor.RefreshAsync();
        _clock.Advance(60);
        Enable();
        var next = Assert.IsType<ManualResetChoice>(State.Choice(null, 1));
        Assert.Equal(RateLimitResetUseStatus.Reset, await _controller.UseAsync(next, _ => Task.FromResult(true)));

        _clock.Advance(30);
        _scenario = "reset-success";
        await _monitor.RefreshAsync();
        Assert.Null(Automatic.NextAttemptAt);
        _clock.Advance(31);
        // The original date has disappeared. Another final minute overlaps
        // the one learned on refresh, while a date exactly 60 s later does not.
        _scenario = "reset-shifted";
        await RestartAsync();
        Assert.True(Automatic.Enabled);
        Assert.Null(Automatic.NextAttemptAt);
        _scenario = "reset-adjacent";
        await _monitor.RefreshAsync();
        Assert.Equal(Expiry, Automatic.NextAttemptAt);
        Assert.Single(File.ReadAllLines(Trace));
    }

    [Fact]
    public async Task LostRepliesKeepOneCardAndKeyAcrossRestartsAndStopAfterThreeSubmissions()
    {
        _scenario = "reset-disconnect";
        Enable();
        await TriggerAsync(60, RateLimitResetUseStatus.Failed);
        var key = Assert.Single(RequestKeys());
        foreach (int delay in new[] { 5, 20 })
        {
            var due = _clock.GetUtcNow().AddSeconds(delay);
            Assert.Equal(due, Automatic.NextAttemptAt);
            await RestartAsync();
            Assert.True(Automatic.Enabled);
            Assert.Equal(due, _clock.Due);
            Assert.Equal(due, State.Original?.RetryAt);
            _clock.Advance(delay - 1);
            _clock.FireQueuedCallback();
            Assert.False(Automatic.IsRunning);
            await TriggerAsync(1, RateLimitResetUseStatus.Failed);
        }
        await RestartAsync();
        Assert.True(Automatic.Enabled);
        Assert.Equal(3, State.Original?.AutomaticAttempts);
        Assert.Null(_clock.Due);
        _clock.FireQueuedCallback();
        Assert.False(Automatic.IsRunning);
        Assert.Equal([key, key, key], RequestKeys());
    }

    [Fact]
    public async Task LosingTheLastAttemptDoesNotSuppressAnExactlyAdjacentWindow()
    {
        _scenario = "reset-adjacent";
        await _monitor.RefreshAsync();
        _clock.Advance(115);
        Enable();
        await TriggerAsync(1, RateLimitResetUseStatus.Failed);
        Assert.True(State.Pending);
        Assert.Equal(Expiry, _clock.Due);
        await TriggerAsync(4, RateLimitResetUseStatus.Reset);
        Assert.False(State.Pending);
        Assert.Equal(["card-" + FakeCli.Marker, "card-" + FakeCli.Marker + "-2"],
            File.ReadAllLines(Trace).Select(line => JsonSerializer.Deserialize<JsonElement>(line).GetProperty("creditId").GetString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnconfirmedManualSubmissionCannotBeTakenOverAfterRestart(bool retryAutomatic)
    {
        _scenario = "reset-disconnect";
        Enable();
        if (retryAutomatic) await TriggerAsync(60, RateLimitResetUseStatus.Failed);
        Assert.Equal(retryAutomatic, Choice.RetryPending);
        Assert.Equal(RateLimitResetUseStatus.Failed, await _controller.UseAsync(Choice, _ => Task.FromResult(true)));
        await RestartAsync();
        Assert.True(Automatic.Enabled);
        Assert.True(State.Pending);
        Assert.True(Choice.RetryPending);
        Assert.Null(State.Original!.AutomaticExpiry);
        Assert.Null(_clock.Due);
        _clock.Advance(retryAutomatic ? 5 : 60);
        _clock.FireQueuedCallback();
        Assert.False(Automatic.IsRunning);
        var keys = RequestKeys();
        Assert.Equal(retryAutomatic ? 2 : 1, keys.Length);
        Assert.Single(keys.Distinct());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OptOutAndUncleanExitKeepThePendingRequestWithoutRestoringConsent(bool optOut)
    {
        Enable();
        using var other = MacResetFiles.TryOpen(Folder);
        Assert.Null(other);
        _scenario = "reset-disconnect";
        await TriggerAsync(60, RateLimitResetUseStatus.Failed);
        if (optOut) Assert.True(_controller.SetAutomatic(false, Automatic));
        await RestartAsync(clean: optOut);
        Assert.False(Automatic.Enabled);
        Assert.True(State.Pending);
        Assert.Null(_clock.Due);
        _clock.Advance(5);
        _clock.FireQueuedCallback();
        Assert.False(Automatic.IsRunning);
        Assert.Single(RequestKeys());
    }

    private void Enable() => Assert.True(_controller.SetAutomatic(true, Automatic));

    private async Task TriggerAsync(int seconds, RateLimitResetUseStatus expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _clock.Advance(seconds);
        while (Automatic.IsRunning) await _changed.WaitAsync(timeout.Token);
        Assert.Equal(expected, Automatic.LastResult);
    }

    private Guid[] RequestKeys() => File.ReadAllLines(Trace).Select(line =>
    {
        var request = JsonSerializer.Deserialize<JsonElement>(line);
        Assert.Equal("card-" + FakeCli.Marker, request.GetProperty("creditId").GetString());
        return request.GetProperty("idempotencyKey").GetGuid();
    }).ToArray();

    private async Task RestartAsync(bool clean = true)
    {
        await _controller.StopAsync();
        await _monitor.DisposeAsync();
        Assert.True(_controller.Release(clean));
        await InitializeAsync();
    }

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        await _controller.DisposeAsync();
        await _monitor.DisposeAsync();
        _changed.Dispose();
        _home.Delete(recursive: true);
    }
}
