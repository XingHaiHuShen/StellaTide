using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Settings;
using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Views;
using StellaTide.MacCheck;
using StellaTide.MacCheck.Tests;
using static StellaTide.Mac.Tests.PanelLayoutChecks;

namespace StellaTide.Mac.Tests;

public sealed class MacManualResetTests : IAsyncDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("stellatide-manual-");
    private readonly UsageMonitor _monitor;
    private readonly MacResetHost _host;
    private readonly SemaphoreSlim _changed = new(0);
    private UsageSnapshot? _shown;
    private string _mode = "reset-success";
    private int _reads;
    private string Folder => Path.Combine(MacBundleVerifierCheck.PhysicalPath(_home.FullName), "Resets");
    private string Trace => Path.Combine(_home.FullName, "requests.jsonl");
    private MacResetController Controller => Assert.IsType<MacResetController>(_host.Current);
    private MacResetState State => Controller.State(_shown, fresh: true);

    public MacManualResetTests()
    {
        var provider = new MacUsageProvider(_ => new(CliSource.Path, "/synthetic/codex", true, false),
            (_, argument) =>
            {
                if (argument == "--version") return FakeCli.Launch("version");
                Assert.Equal("app-server", argument);
                Interlocked.Increment(ref _reads);
                return _mode == "unauthorized" ? FakeCli.Launch(_mode) : FakeCli.Launch(_mode, Trace);
            });
        _monitor = new(provider);
        _monitor.SnapshotUpdated += snapshot => _shown = snapshot;
        _host = new(_monitor, () => _changed.Release(), Folder);
    }

    private async Task StartAsync(string mode = "reset-success")
    {
        _mode = mode;
        Assert.Null(_host.Current);
        _host.Start();
        await _monitor.StartAsync();
        Assert.NotNull(_shown);
    }

    private PanelLayout Page()
    {
        var panel = QuotaPanel.From(new Reading(_shown, Refreshing: false), MenuMode.FiveHours);
        var page = CreditPanel.Build(_shown!.ReadOnlyDetails!, panel, DateTimeOffset.Now, state: State);
        CheckBounds(page);
        return page;
    }

    private ManualResetChoice Choice() =>
        Assert.IsType<ManualResetChoice>(Button(Page(), Command.UseReset).ResetChoice);

    private JsonElement[] Writes() => File.ReadAllLines(Trace).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
    private static Task<bool> Yes(CancellationToken _) => Task.FromResult(true);

    [Theory]
    [InlineData("reset-success", RateLimitResetUseStatus.Reset)]
    [InlineData("reset-routing", RateLimitResetUseStatus.Reset)]
    [InlineData("reset-permanent", RateLimitResetUseStatus.Reset)]
    [InlineData("reset-count", RateLimitResetUseStatus.Reset)]
    [InlineData("reset-no-credit", RateLimitResetUseStatus.NoCredit)]
    [InlineData("reset-already", RateLimitResetUseStatus.AlreadyRedeemed)]
    [InlineData("reset-nothing", RateLimitResetUseStatus.NothingToReset)]
    public async Task UsesTheChosenActionOnceThenRefreshesWithoutDisclosingItsId(string mode, RateLimitResetUseStatus expected)
    {
        await StartAsync(mode);
        var choice = Choice();
        var prompt = ResetText.Manual(choice, DateTimeOffset.Now);
        Assert.DoesNotContain(FakeCli.Marker, prompt.ToString());
        Assert.DoesNotContain(FakeCli.Marker, choice.ToString());
        Assert.Contains("80%", prompt.Explanation);
        Assert.Equal(mode == "reset-count", choice.Credit is null);
        Assert.Equal(mode == "reset-permanent", choice.Credit?.HasNoExpiry == true);
        Assert.False(File.Exists(Trace));
        Assert.Equal(expected, await Controller.UseAsync(choice, Yes));
        Assert.Equal(expected, State.ManualResult);
        Assert.False(State.Pending);
        Assert.Equal(3, _reads);
        var request = Assert.Single(Writes());
        Assert.True(Guid.TryParse(request.GetProperty("idempotencyKey").GetString(), out _));
        Assert.Equal(mode != "reset-count", request.TryGetProperty("creditId", out var id));
        if (choice.Credit is not null) Assert.Equal(choice.Credit.Id, id.GetString());
        Assert.Null(await Controller.UseAsync(choice, Yes));
        Assert.Single(Writes());
    }

    [Fact]
    public async Task EqualDatesHaveDistinctBindingsAndOnlyTheSecondChosenCardIsSent()
    {
        await StartAsync("reset-pair");
        var choices = Page().Parts.OfType<Control>().Where(button => button.Action == Command.UseReset)
            .Select(button => button.ResetChoice!).ToArray();
        Assert.Equal(2, choices.Length);
        Assert.Equal(choices[0].Credit!.ExpiresAt, choices[1].Credit!.ExpiresAt);
        Assert.NotEqual(choices[0].Credit!.Id, choices[1].Credit!.Id);
        Assert.Equal(RateLimitResetUseStatus.Reset, await Controller.UseAsync(choices[1], Yes));
        Assert.Equal(choices[1].Credit!.Id, Assert.Single(Writes()).GetProperty("creditId").GetString());
    }

    [Fact]
    public async Task CancellationAndDuplicateActionsNeverStartAPreflight()
    {
        await StartAsync();
        var choice = Choice();
        var response = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Controller.UseAsync(choice, token => response.Task.WaitAsync(token));
        Assert.True(State.Busy);
        Assert.False(Button(Page(), Command.UseReset).Enabled);
        Assert.Null(await Controller.UseAsync(choice, Yes));
        response.SetResult(false);
        Assert.Null(await first);
        Assert.Equal(1, _reads);
        Assert.False(File.Exists(Trace));
        Assert.False(State.Busy);
    }

    [Theory]
    [InlineData("reset-success", "reset-no-account", RateLimitResetUseStatus.AccountUnverified)]
    [InlineData("reset-success", "reset-other-account", RateLimitResetUseStatus.AccountUnverified)]
    [InlineData("reset-success", "reset-count", RateLimitResetUseStatus.NoCredit)]
    [InlineData("reset-success", "reset-removed", RateLimitResetUseStatus.NoCredit)]
    [InlineData("reset-success", "reset-shifted", RateLimitResetUseStatus.NoCredit)]
    [InlineData("reset-count", "reset-success", RateLimitResetUseStatus.NoCredit)]
    public async Task AChangedPreflightCannotChangeTheChoice(string initial, string next, RateLimitResetUseStatus expected)
    {
        await StartAsync(initial);
        var choice = Choice();
        _mode = next;
        Assert.Equal(expected, await Controller.UseAsync(choice, Yes));
        Assert.False(State.Pending);
        Assert.False(File.Exists(Trace));
    }

    [Theory]
    [InlineData("before-confirmation")]
    [InlineData("during-confirmation")]
    [InlineData("after-save")]
    public async Task ManualExpiryReturnsNoCreditWithoutSendingOrLeavingANewKey(string stage)
    {
        var files = Assert.IsType<MacResetFiles>(MacResetFiles.TryOpen(Folder));
        // Use the journal write as the boundary, independent of CLI startup time.
        DateTimeOffset? expiry = null;
        var clock = new ExpiryClock(() => expiry is { } at && (stage != "after-save" || files.ReadAttempts() is not null)
            ? at : DateTimeOffset.UtcNow);
        await using var controller = new MacResetController(_monitor, files, () => { }, clock);
        await _monitor.StartAsync();
        var card = Assert.Single(_shown!.ResetLimits.ResetCredits!.Credits!);
        var choice = Assert.IsType<ManualResetChoice>(controller.State(_shown, fresh: true).Choice(card, 1));
        if (stage == "before-confirmation") expiry = card.ExpiresAt;
        var confirmed = false;
        var result = await controller.UseAsync(choice, _ =>
        {
            confirmed = true;
            expiry = card.ExpiresAt;
            return Task.FromResult(true);
        });

        Assert.Equal(stage != "before-confirmation", confirmed);
        Assert.Equal(RateLimitResetUseStatus.NoCredit, result);
        Assert.False(File.Exists(Trace));
        Assert.Equal(stage == "after-save" ? "[]" : null, files.ReadAttempts());
    }

    private sealed class ExpiryClock(Func<DateTimeOffset> now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now();
    }

    [Theory]
    [InlineData("reset-other-account")]
    [InlineData("reset-empty")]
    [InlineData("reset-missing")]
    [InlineData("reset-malformed")]
    [InlineData("reset-switch")]
    [InlineData("reset-null")]
    [InlineData("reset-legacy-handshake")]
    [InlineData("reset-switch-twice")]
    [InlineData("unauthorized")]
    public async Task AnOldAlertCannotFollowAnAccountSwitchAndReturn(string change)
    {
        await StartAsync();
        var choice = Choice();
        var observed = State.Automatic!;
        var result = await Controller.UseAsync(choice, async token =>
        {
            _mode = change;
            await _monitor.RefreshAsync(token);
            Assert.False(File.Exists(Trace));
            Assert.Equal(change is "reset-switch-twice" or "reset-empty" or "reset-missing" or "reset-malformed"
                or "unauthorized", _monitor.IsAccountPending);
            _mode = "reset-success";
            await _monitor.RefreshAsync(token);
            return true;
        });
        Assert.Equal(RateLimitResetUseStatus.AccountUnverified, result);
        Assert.Equal(3, _reads);
        Assert.False(Controller.SetAutomatic(true, observed));
        Assert.Null(State.ManualResult);
        Assert.False(File.Exists(Trace));
    }

    [Theory]
    [InlineData("reset-routing")]
    [InlineData("reset-owner-empty")]
    public async Task SameOwnerRefreshStillRequiresAFreshSuccessfulPreflight(string scenario)
    {
        await StartAsync();
        var generation = _monitor.AccountGeneration;
        var result = await Controller.UseAsync(Choice(), async token =>
        {
            _mode = scenario;
            await _monitor.RefreshAsync(token);
            Assert.Same(generation, _monitor.AccountGeneration);
            if (scenario == "reset-owner-empty") Assert.Null(_monitor.CurrentResetLimits);
            _mode = "reset-success";
            return true;
        });
        Assert.Equal(RateLimitResetUseStatus.Reset, result);
        Assert.Single(Writes());
        Assert.Equal(4, _reads);
    }

    [Fact]
    public async Task UnidentifiedQuotaIsViewOnly()
    {
        await StartAsync("reset-no-account");
        Assert.False(State.Ready);
        Assert.DoesNotContain(Page().Parts, part => part is Control { Action: Command.UseReset });
        Assert.False(Controller.SetAutomatic(true, State.Automatic!));
        Assert.False(File.Exists(Trace));
    }

    [Fact]
    public async Task AStaleOptOutCannotSilentlyReportSuccessForAnotherAccount()
    {
        await StartAsync();
        Assert.True(Controller.SetAutomatic(true, State.Automatic!));
        var observed = State.Automatic!;
        _mode = "reset-other-account";
        await _monitor.RefreshAsync();
        Assert.False(Controller.SetAutomatic(false, observed));
        Assert.False(State.Automatic!.Enabled);
        _mode = "reset-success";
        await _monitor.RefreshAsync();
        Assert.True(State.Automatic!.Enabled);
        Assert.True(Controller.SetAutomatic(false, State.Automatic!));
        Assert.False(State.Automatic!.Enabled);
    }

    [Theory]
    [InlineData("reset-removed")]
    [InlineData("reset-shifted")]
    [InlineData("reset-permanent")]
    public async Task AChangedCardDoesNotTurnAnUncertainResultIntoANewOffer(string reading)
    {
        await StartAsync("reset-disconnect");
        Assert.Equal(RateLimitResetUseStatus.Failed, await Controller.UseAsync(Choice(), Yes));
        _mode = reading;
        await _monitor.RefreshAsync();
        Assert.True(State.Pending);
        Assert.False(State.CanRetry);
        Assert.False(Button(Page(), Command.UseReset).Enabled);
        Assert.Contains(Page().Parts.OfType<Caption>(), caption => caption.Value.Contains("Codex", StringComparison.Ordinal)
            && caption.Value.Length > 6);
        Assert.Single(Writes());
    }

    [Fact]
    public async Task PendingCountOnlyRequestWaitsForAValidWindowAndRetainsItsKey()
    {
        await StartAsync("reset-count-lost");
        Assert.Equal(RateLimitResetUseStatus.Failed, await Controller.UseAsync(Choice(), Yes));
        var original = Assert.Single(Writes()).GetProperty("idempotencyKey").GetGuid();
        _mode = "reset-count-past";
        await _monitor.RefreshAsync();
        Assert.True(State.Pending);
        Assert.False(State.CanRetry);
        Assert.DoesNotContain(Page().Parts, part => part is Control { Action: Command.UseReset, Enabled: true });
        Assert.Single(Writes());
        _mode = "reset-count-retry";
        await _monitor.RefreshAsync();
        Assert.True(State.CanRetry);
        Assert.Equal(RateLimitResetUseStatus.Reset, await Controller.UseAsync(Choice(), Yes));
        Assert.Equal([original, original], Writes().Select(write => write.GetProperty("idempotencyKey").GetGuid()));
    }

    [Theory]
    [InlineData("reset-count-lost", "reset-count-retry")]
    [InlineData("reset-disconnect", "reset-already")]
    [InlineData("reset-unknown", "reset-success")]
    [InlineData("reset-error", "reset-success")]
    public async Task AnUncertainResultSurvivesRefreshAndRollbackAndRequiresExplicitSameKeyRetry(string first, string retry)
    {
        await StartAsync(first);
        Assert.Equal(RateLimitResetUseStatus.Failed, await Controller.UseAsync(Choice(), Yes));
        Assert.True(State.Pending);
        _mode = retry;
        await _monitor.RefreshAsync();
        await RollBackAsync();
        var choice = Choice();
        Assert.True(choice.RetryPending);
        Assert.Equal(first == "reset-count-lost", choice.Credit is null);
        Assert.Null(await Controller.UseAsync(choice, _ => Task.FromResult(false)));
        var sent = Assert.Single(Writes());
        Assert.True(State.Pending);
        Assert.Equal(retry == "reset-already" ? RateLimitResetUseStatus.AlreadyRedeemed : RateLimitResetUseStatus.Reset,
            await Controller.UseAsync(choice, Yes));
        var requests = Writes();
        Assert.Equal(2, requests.Length);
        Assert.Equal(sent.GetRawText(), requests[1].GetRawText());
        Assert.False(State.Pending);
    }

    [Fact]
    public async Task DisablingCodexAfterReservingTheKeyCancelsTheWriteWithoutReportingFailure()
    {
        await _monitor.StartAsync();
        var card = Assert.Single(_shown!.ResetLimits.ResetCredits!.Credits!);
        using var files = Assert.IsType<MacResetFiles>(MacResetFiles.TryOpen(Folder));
        RateLimitResetUseCase? use = null;
        int saves = 0;
        var journal = new ResetAttemptJournal(files.ReadAttempts, content =>
        {
            files.WriteAttempts(content);
            // Pause after preflight, before the Mac transport runs its final write guard.
            if (++saves == 1) use!.TryDisableSource(() => true);
        });
        use = new RateLimitResetUseCase(new MacResetConsumer(journal), _monitor);

        Assert.Null(await use.TryUseAsync(card.Id, Yes));
        Assert.False(File.Exists(Trace));
        Assert.Equal(2, saves);
        Assert.Equal("[]", files.ReadAttempts());
    }

    [Fact]
    public async Task AFailedSaveAfterSuccessLeavesTheOriginalRequestForAConfirmedRetry()
    {
        await _monitor.StartAsync();
        var account = Assert.IsType<string>(_shown!.ResetLimits.AccountKey);
        var card = Assert.Single(_shown.ResetLimits.ResetCredits!.Credits!);
        using (var files = Assert.IsType<MacResetFiles>(MacResetFiles.TryOpen(Folder)))
        {
            int saves = 0;
            var consumer = new MacResetConsumer(new ResetAttemptJournal(files.ReadAttempts, content =>
            {
                // The first write reserves the key. Lose only the acknowledgement.
                if (++saves == 2) throw new IOException("Synthetic write failure");
                files.WriteAttempts(content);
            }));
            string? paused = null;
            consumer.StorageFailed += key => paused = key;
            var use = new RateLimitResetUseCase(consumer, _monitor);
            var context = new ResetContext(account) { SelectedCredit = card };
            var result = await use.TryUseAsync(card.Id, Yes, context, CancellationToken.None);
            Assert.Equal(RateLimitResetUseStatus.Failed, result?.Status);
            Assert.True(consumer.StorageError);
            Assert.Equal(account, paused);
            Assert.Equal(2, saves);
        }
        var original = Assert.Single(Writes()).GetRawText();
        _mode = "reset-already";
        _host.Start();
        await _monitor.RefreshAsync();
        Assert.Single(Writes());
        Assert.True(State.Pending);
        var choice = Choice();
        Assert.True(choice.RetryPending);
        Assert.Equal(RateLimitResetUseStatus.AlreadyRedeemed, await Controller.UseAsync(choice, Yes));
        Assert.Equal([original, original], Writes().Select(request => request.GetRawText()));
        Assert.False(State.Pending);
    }

    [Fact]
    public async Task UnreadableJournalPreventsConsumptionAndDisarmsAutomaticUse()
    {
        await StartAsync();
        Assert.True(Controller.SetAutomatic(true, State.Automatic!));
        var choice = Choice();
        Directory.CreateDirectory(Path.Combine(Folder, "pending-rate-limit-reset.json"));
        Assert.Equal(RateLimitResetUseStatus.Failed, await Controller.UseAsync(choice, Yes));
        Assert.False(File.Exists(Trace));
        Assert.True(State.StorageError);
        Assert.False(State.Automatic!.Enabled);
        Assert.False(Controller.SetAutomatic(true, State.Automatic));
        Assert.Contains("Codex", ResetText.Status(State, null, false, false));
    }

    [Fact]
    public async Task FailedRelaunchReacquiresTheLeaseAndRestoresOnlyCleanGrants()
    {
        await StartAsync();
        Assert.True(Controller.SetAutomatic(true, State.Automatic!));
        var old = Controller;
        await RollBackAsync();
        Assert.NotSame(old, Controller);
        Assert.True(State.Automatic!.Enabled);
        Assert.False(File.Exists(Trace));
    }

    [Fact]
    public async Task DisablingCodexRevokesEveryAccountAndPreservesAnUncertainRequest()
    {
        using (var seed = Assert.IsType<MacResetFiles>(MacResetFiles.TryOpen(Folder)))
        {
            var grants = new MacAutoResetPreferences(seed);
            Assert.True(grants.TrySetEnabled(new string('A', 64), true));
            Assert.True(grants.TrySetEnabled(new string('B', 64), true));
            seed.WriteAccounts(revoked: true, JsonSerializer.Serialize(new[] { new string('C', 64) }));
        }
        await StartAsync("reset-disconnect");
        Assert.True(Controller.SetAutomatic(true, State.Automatic!));
        Assert.Equal(RateLimitResetUseStatus.Failed, await Controller.UseAsync(Choice(), Yes));
        Assert.True(State.Pending);
        var journal = Path.Combine(Folder, "pending-rate-limit-reset.json");
        var before = File.ReadAllText(journal);
        var detached = Assert.IsType<MacResetController>(_host.Detach());
        await detached.StopAsync();
        Assert.True(detached.Release(clean: false, revoke: true));
        using (var saved = Assert.IsType<MacResetFiles>(MacResetFiles.TryOpen(Folder)))
        {
            Assert.Equal("[]", saved.ReadAccounts(revoked: false));
            Assert.Contains(new string('C', 64), saved.ReadAccounts(revoked: true));
            Assert.Equal(before, saved.ReadAttempts());
        }
        await using var replacement = new MacResetHost(_monitor, () => { }, Folder, MacSourceStore.ClearGrants);
        replacement.Start();
        await _monitor.RefreshAsync();
        var state = replacement.Current!.State(_shown, fresh: true);
        Assert.True(state.Pending);
        Assert.False(state.Automatic!.Enabled);
        Assert.Single(Writes());
    }

    [Fact]
    public async Task DisablingTheRunningSourceDrainsAnInflightUseBeforeReleasingOwnership()
    {
        var provider = new MacUsageProvider(_ => new(CliSource.Path, "/synthetic/codex", true, false),
            (_, arg) => arg == "--version" ? FakeCli.Launch("version") : FakeCli.Launch("reset-inflight", Trace));
        var run = new MacCodexRun(() => _changed.Release(), _ => Assert.Fail(), provider, Folder);
        var plugins = new MacPanelPlugins(7, _ => Assert.Fail(), _ => Assert.Fail(), run.Activity);
        Task<RateLimitResetUseStatus?> request;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            run.Start(plugins, monitorSessions: false);
            var controller = Assert.IsType<MacResetController>(run.Resets.Current);
            MacResetState state;
            while (!(state = controller.State(run.Reading.Snapshot, fresh: true)).Ready)
                await _changed.WaitAsync(timeout.Token);
            var credit = Assert.Single(state.Source!.ResetLimits.ResetCredits!.Credits!);
            request = controller.UseAsync(Assert.IsType<ManualResetChoice>(state.Choice(credit, 1)), Yes);
            while (!File.Exists(Trace)) await Task.Delay(20, timeout.Token);
        }
        finally { await run.StopAsync(plugins, clean: false, revoke: true); }

        Assert.Equal(RateLimitResetUseStatus.TimedOut, await request);
        using var replacement = Assert.IsType<MacResetFiles>(MacResetFiles.TryOpen(Folder));
        Assert.Contains(Assert.Single(Writes()).GetProperty("idempotencyKey").GetString()!, replacement.ReadAttempts());
        Assert.Equal("[]", replacement.ReadAccounts(revoked: false));
    }

    [Fact]
    public async Task RollbackDoesNotStartAnInactiveResetService()
    {
        await _host.DuringUpdateAsync(_ => Task.FromResult(new InstallResult(UpdateStage.ManualInstall)));
        Assert.Null(_host.Current);
        Assert.False(Directory.Exists(Folder));
        Assert.Equal(0, _reads);
    }

    [Fact]
    public async Task RevocationMustSucceedBeforeReopeningTheResetService()
    {
        await using var host = new MacResetHost(_monitor, () => { }, Folder, _ => false);
        host.Start();
        Assert.Null(host.Current);
        using var lease = Assert.IsType<MacResetFiles>(MacResetFiles.TryOpen(Folder));
        Assert.Equal(0, _reads);
    }

    [Fact]
    public async Task AShutdownDuringVerificationCannotWriteACleanRelaunchGrant()
    {
        await StartAsync();
        Assert.True(Controller.SetAutomatic(true, State.Automatic!));
        await _host.DuringUpdateAsync(async transfer =>
        {
            Assert.Null(MacResetFiles.TryOpen(Folder));
            await _host.DisposeAsync();
            Assert.Throws<OperationCanceledException>(transfer);
            return new(UpdateStage.ManualInstall);
        });
        Assert.Null(_host.Current);
        using var files = Assert.IsType<MacResetFiles>(MacResetFiles.TryOpen(Folder));
        Assert.False(new MacAutoResetPreferences(files).IsEnabled(_monitor.AccountKey!));
    }

    [Fact]
    public async Task AFailedGrantWriteAtTheHandoffRaisesOneWarning()
    {
        await StartAsync();
        Assert.True(Controller.SetAutomatic(true, State.Automatic!));
        var grant = Path.Combine(Folder, "auto-reset-accounts.json");
        await _host.DuringUpdateAsync(transfer =>
        {
            // The private synthetic grant is deliberately unreadable to the store.
            File.WriteAllText(grant, "{");
            transfer();
            Assert.True(_host.GrantWarningPending);
            return Task.FromResult(new InstallResult(UpdateStage.Installed));
        });
        Assert.True(_host.TakeGrantWarning());
        Assert.False(_host.TakeGrantWarning());
    }

    [Fact]
    public async Task TheReplacementOnlyAcquiresSavedConsentAtTheCommitPoint()
    {
        await StartAsync();
        Assert.True(Controller.SetAutomatic(true, State.Automatic!));
        var account = _monitor.AccountKey!;
        await _host.DuringUpdateAsync(transfer =>
        {
            Assert.Null(MacResetFiles.TryOpen(Folder));
            Assert.DoesNotContain(account, File.ReadAllText(Path.Combine(Folder, "auto-reset-accounts.json")));
            transfer();
            using var candidate = Assert.IsType<MacResetFiles>(MacResetFiles.TryOpen(Folder));
            Assert.True(new MacAutoResetPreferences(candidate).IsEnabled(account));
            return Task.FromResult(new InstallResult(UpdateStage.Installed));
        });
        Assert.False(_host.TakeGrantWarning());
        Assert.Null(_host.Current);
        Assert.False(File.Exists(Trace));
    }

    [Fact]
    public async Task AcceptedUpdateReleasesOnlyAfterAnInflightWriteHasBeenRecorded()
    {
        await StartAsync("reset-inflight");
        var manual = Controller.UseAsync(Choice(), Yes);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!File.Exists(Trace)) await Task.Delay(20, timeout.Token);
        var result = await _host.DuringUpdateAsync(transfer =>
        {
            Assert.Null(_host.Current);
            Assert.Null(MacResetFiles.TryOpen(Folder));
            transfer();
            using var replacement = Assert.IsType<MacResetFiles>(MacResetFiles.TryOpen(Folder));
            Assert.Contains(Assert.Single(Writes()).GetProperty("idempotencyKey").GetString()!, replacement.ReadAttempts());
            return Task.FromResult(new InstallResult(UpdateStage.Installed));
        });
        Assert.Equal(UpdateStage.Installed, result.Stage);
        Assert.Equal(RateLimitResetUseStatus.TimedOut, await manual);
        _host.Start();
        Assert.Null(_host.Current);
    }

    private async Task RollBackAsync()
    {
        var last = _shown;
        var result = await _host.DuringUpdateAsync(_ =>
        {
            Assert.Null(_host.Current);
            Assert.Null(MacResetFiles.TryOpen(Folder));
            return Task.FromResult(new InstallResult(UpdateStage.ManualInstall));
        });
        Assert.Equal(UpdateStage.ManualInstall, result.Stage);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (ReferenceEquals(last, _shown) || !State.Ready) await _changed.WaitAsync(timeout.Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _monitor.DisposeAsync();
        _changed.Dispose();
        _home.Delete(recursive: true);
    }
}
