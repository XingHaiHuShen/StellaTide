using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Tests;

public sealed class AutoResetServiceTests : IAsyncLifetime, IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly ResetTestClock _clock = new();
    private readonly Preferences _preferences = new();
    private readonly Source _source;
    private readonly UsageMonitor _monitor;
    private readonly RateLimitResetUseCase _reset;
    private readonly AutoResetService _service;

    public AutoResetServiceTests()
    {
        _source = new Source(_clock);
        _monitor = new UsageMonitor(_source, clock: new QuotaClock(_clock));
        _reset = new RateLimitResetUseCase(_source, _monitor);
        _service = new AutoResetService(_monitor, _reset, _preferences, _clock);
    }

    [Fact]
    public async Task OnlyTheTargetCardIsRedeemedOneMinuteBeforeExpiryAndStaleResponsesDoNotRepeat()
    {
        _source.Credits = [Card("later", 240), Card("b"), Card("a")];
        await EnableAsync();

        Assert.Equal(At(60), _service.Current.NextAttemptAt);
        _clock.Advance(59);
        Assert.Empty(_source.Used);
        var result = await TriggerAsync(1);
        Assert.Equal(RateLimitResetUseStatus.Reset, result.LastResult);
        Assert.Equal("a", Assert.Single(_source.Used));
        Assert.Equal(3, _source.Reads); // initial, preflight and post-redemption
        Assert.Equal(At(180), result.NextAttemptAt);

        await _monitor.RefreshAsync();
        _clock.FireQueuedCallback();
        Assert.Equal(At(180), _clock.Due);
        _clock.Advance(61);
        Assert.Single(_source.Used);
    }

    [Fact]
    public async Task ConsentIsAccountSpecificAndAnOpenConfirmationCannotFollowAnAccountSwitch()
    {
        Assert.False(_service.Current.CanEnable);
        await _monitor.RefreshAsync();
        var observed = _service.Current;
        Assert.True(observed.CanEnable);
        Assert.False(observed.Enabled);
        Assert.Null(_clock.Due);
        _source.Account = "other";
        await _monitor.RefreshAsync();
        Assert.Equal(observed with { AccountGeneration = _service.Current.AccountGeneration }, _service.Current);
        Assert.False(_service.TrySetEnabled(true, observed));
        Assert.True(_service.TrySetEnabled(true, _service.Current));
        _source.Account = null;
        await _monitor.RefreshAsync();
        Assert.False(_service.Current.CanEnable);
        Assert.False(_service.TrySetEnabled(true, _service.Current));
        Assert.Null(_clock.Due);
        _source.Account = "first";
        await _monitor.RefreshAsync();
        Assert.False(_service.Current.Enabled);
        _source.Account = "other";
        await _monitor.RefreshAsync();
        Assert.True(_service.Current.Enabled);
    }

    [Fact]
    public async Task OnlyACleanStopCanRearmTheAccountsUsedInThisRun()
    {
        _preferences.TrySetEnabled("first", true);
        _preferences.TrySetEnabled("other", true);
        await _monitor.RefreshAsync();
        Assert.True(_service.Current.Enabled);
        Assert.False(_preferences.IsEnabled("first"));
        Assert.True(_preferences.IsEnabled("other"));

        // A replacement process after a crash has only the saved preferences.
        var afterCrash = new ResetTestClock();
        await using (var replacement = new AutoResetService(_monitor, _reset, _preferences, afterCrash))
        {
            await _monitor.RefreshAsync();
            Assert.False(replacement.Current.Enabled);
            Assert.Null(afterCrash.Due);
        }

        Assert.False(_service.SaveForCleanExit());
        await _service.DisposeAsync();
        Assert.False(_preferences.IsEnabled("first"));
        Assert.True(_service.SaveForCleanExit());
        Assert.True(_preferences.IsEnabled("first"));
        await using var restarted = new AutoResetService(_monitor, _reset, _preferences, _clock);
        await _monitor.RefreshAsync();
        Assert.True(restarted.Current.Enabled);
        _preferences.BlockWrites = true;
        await restarted.DisposeAsync();
        Assert.False(restarted.SaveForCleanExit());
        Assert.False(_preferences.IsEnabled("first"));
        Assert.True(_preferences.IsEnabled("other"));
    }

    [Fact]
    public async Task StoredConsentMustBeDisarmedBeforeScheduling()
    {
        _preferences.TrySetEnabled("first", true);
        _preferences.BlockWrites = true;
        await _monitor.RefreshAsync();
        Assert.False(_service.Current.Enabled);
        Assert.True(_service.Current.PreferenceError);
        Assert.Null(_clock.Due);
        _preferences.BlockWrites = false;
        Assert.True(_service.TrySetEnabled(true, _service.Current));
        Assert.False(_preferences.IsEnabled("first"));
        Assert.Equal(At(60), _clock.Due);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedStartupDisarmIsRetriedWithoutReactivatingTheAccount(bool refresh)
    {
        _preferences.TrySetEnabled("first", true);
        _preferences.TrySetEnabled("other", true);
        _preferences.BlockWrites = true;
        await _monitor.RefreshAsync();
        Assert.True(_service.Current.PreferenceError);
        Assert.False(_service.TrySetEnabled(false, _service.Current));
        _preferences.BlockWrites = false;
        if (refresh)
        {
            await _monitor.RefreshAsync();
            Assert.False(_service.Current.PreferenceError);
            Assert.False(_service.Current.Enabled);
            Assert.False(_preferences.IsEnabled("first"));
        }
        await _service.DisposeAsync();
        Assert.True(_service.SaveForCleanExit());
        Assert.False(_preferences.IsEnabled("first"));
        Assert.True(_preferences.IsEnabled("other"));
    }

    [Fact]
    public async Task FailedOptOutCannotReviveAfterRestart()
    {
        _preferences.TrySetEnabled("other", true);
        await EnableAsync();
        _preferences.BlockWrites = true;
        Assert.True(_service.TrySetEnabled(false, _service.Current));
        Assert.False(_service.Current.Enabled);
        await _service.DisposeAsync();

        _preferences.BlockWrites = false;
        await using var restarted = new AutoResetService(_monitor, _reset, _preferences, _clock);
        await _monitor.RefreshAsync();
        Assert.False(restarted.Current.Enabled);
        Assert.Null(_clock.Due);
        _source.Account = "other";
        await _monitor.RefreshAsync();
        Assert.True(restarted.Current.Enabled);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("one")]
    public async Task FailedQuotaReadDuringManualConfirmationCannotSpendAReset(string? id)
    {
        await _monitor.RefreshAsync();
        var result = await _reset.TryUseAsync(id, async token =>
        {
            _source.Account = "other";
            _source.FailReads = true;
            await _monitor.RefreshAsync(token);
            return true;
        });
        Assert.Equal(RateLimitResetUseStatus.AccountUnverified, result?.Status);
        Assert.Empty(_source.Used);
    }

    [Fact]
    public async Task AnUnidentifiedAccountCannotAuthorizeANewlyIdentifiedOne()
    {
        _source.Account = null;
        await _monitor.RefreshAsync();
        var stale = new ResetContext(_monitor.AccountKey);
        _source.Account = "other";
        await _monitor.RefreshAsync();
        var result = await _reset.TryUseAsync(null, _ => Task.FromResult(true), stale, CancellationToken.None);
        Assert.Equal(RateLimitResetUseStatus.AccountUnverified, result?.Status);
        Assert.Empty(_source.Used);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("one")]
    public async Task ANotificationInvalidatesAnOpenDialogEvenWhenTheSameAccountReturns(string? creditId)
    {
        await _monitor.StartAsync();
        var result = await _reset.TryUseAsync(creditId, _ =>
        {
            _source.FailReads = true;
            _source.ChangeAccount();
            Assert.True(_monitor.IsAccountPending);
            Assert.Null(_monitor.AccountKey);
            Assert.False(_service.Current.CanEnable);
            _source.FailReads = false;
            _source.ChangeAccount();
            Assert.Equal("first", _monitor.AccountKey);
            return Task.FromResult(true);
        });
        Assert.Equal(RateLimitResetUseStatus.AccountUnverified, result?.Status);
        Assert.Empty(_source.Used);
    }

    [Fact]
    public async Task SigningBackIntoTheSameAccountAfterPreflightInvalidatesManualSubmission()
    {
        await _monitor.StartAsync();
        var original = _monitor.AccountGeneration;
        _source.BeforeWrite = _ =>
        {
            _source.ChangeAccount();
            return Task.CompletedTask;
        };

        var result = await _reset.UseAsync(null);

        Assert.Equal("first", _monitor.AccountKey);
        Assert.NotSame(original, _monitor.AccountGeneration);
        Assert.Equal(RateLimitResetUseStatus.AccountUnverified, result.Status);
        Assert.Empty(_source.Used);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("other")]
    public async Task ConfirmationRechecksTheAccountEvenWithoutANotification(string? next)
    {
        await _monitor.RefreshAsync();
        _source.Account = next;
        var result = await _reset.TryUseAsync(null, _ => Task.FromResult(true));
        Assert.Equal(RateLimitResetUseStatus.AccountUnverified, result?.Status);
        Assert.Equal(2, _source.Reads);
        Assert.Empty(_source.Used);
    }

    [Fact]
    public async Task NoAccountOrAnOldDisplayedRowCannotRequestTheNextReset()
    {
        _source.Account = null;
        await _monitor.RefreshAsync();
        Assert.Equal(RateLimitResetUseStatus.AccountUnverified, (await _reset.UseAsync(null)).Status);
        _source.Account = "second";
        await _monitor.RefreshAsync();
        var result = await _reset.TryUseAsync(null, _ => Task.FromResult(true),
            new ResetContext("first"), CancellationToken.None);
        Assert.Equal(RateLimitResetUseStatus.AccountUnverified, result?.Status);
        Assert.Empty(_source.Used);
    }

    [Fact]
    public async Task ManualUseRechecksTheGeneralWindowAfterWaitingForTheWriter()
    {
        _source.WindowReset = At(1);
        await _monitor.RefreshAsync();
        _source.BeforeWrite = _ =>
        {
            _clock.JumpWithoutFiring(1);
            return Task.CompletedTask;
        };
        Assert.Equal(RateLimitResetUseStatus.NoCredit, (await _reset.UseAsync("one")).Status);
        Assert.Empty(_source.Used);
        Assert.Equal(At(1), _clock.GetUtcNow());
    }

    [Fact]
    public async Task FreshCountOnlyCreditCanBeUsedOnTheVerifiedAccount()
    {
        _source.Credits = null;
        await _monitor.RefreshAsync();
        var result = await _reset.TryUseAsync(null, _ => Task.FromResult(true));
        Assert.Equal(RateLimitResetUseStatus.Reset, result?.Status);
        Assert.Null(Assert.Single(_source.Used));
        Assert.Equal(3, _source.Reads);
    }

    [Fact]
    public async Task MissingSelectedCardCannotSilentlyBecomeAnotherCard()
    {
        await _monitor.RefreshAsync();
        _source.Credits = [Card("replacement")];
        var result = await _reset.TryUseAsync("one", _ => Task.FromResult(true));
        Assert.Equal(RateLimitResetUseStatus.NoCredit, result?.Status);
        Assert.Empty(_source.Used);
    }

    [Fact]
    public async Task PreferenceFailuresDoNotEnableOrContinueScheduling()
    {
        await _monitor.RefreshAsync();
        _preferences.BlockWrites = true;
        Assert.False(_service.TrySetEnabled(true, _service.Current));
        Assert.False(_service.Current.Enabled);
        _preferences.BlockWrites = false;
        Assert.True(_service.TrySetEnabled(true, _service.Current));
        _preferences.BlockWrites = true;
        Assert.True(_service.TrySetEnabled(false, _service.Current));
        Assert.False(_service.Current.Enabled);
        Assert.Null(_clock.Due);
        _source.Account = null;
        await _monitor.RefreshAsync();
        _source.Account = "first";
        await _monitor.RefreshAsync();
        Assert.False(_service.Current.Enabled);
    }

    [Fact]
    public async Task CountOnlyUnknownTypeFutureGrantMissingExpiryAndOtherUnavailableCardsAreNeverUsed()
    {
        _source.Credits = null;
        await EnableAsync();
        Assert.Null(_clock.Due);
        _source.Credits =
        [
            Card("untyped") with { IsCodexRateLimitReset = false },
            Card("no deadline") with { ExpiresAt = null },
            Card("expired", 0),
            Card("future") with { GrantedAt = At(150) },
            Card("busy") with { Status = "redeeming" },
            Card("gone") with { Status = "redeemed" },
            Card(" ")
        ];
        await _monitor.RefreshAsync();
        Assert.Null(_clock.Due);
        _source.Credits = [Card("available")];
        _source.Available = 0;
        await _monitor.RefreshAsync();
        _clock.Advance(61);
        _clock.FireQueuedCallback();
        Assert.Empty(_source.Used);
        Assert.Null(_clock.Due);
    }

    [Theory]
    [InlineData("switched-account")]
    [InlineData("different-id")]
    [InlineData("new-deadline")]
    [InlineData("no-credit")]
    [InlineData("zero")]
    [InlineData("model-only")]
    [InlineData("window-reset")]
    [InlineData("expired-during-read")]
    public async Task APreflightMustStillConfirmTheSameCardAccountAndGeneralUsage(string change)
    {
        await EnableAsync();
        switch (change)
        {
            case "switched-account": _source.Account = "other"; break;
            case "different-id": _source.Credits = [Card("different")]; break;
            case "new-deadline": _source.Credits = [Card("one", 240)]; break;
            case "no-credit": _source.Available = 0; break;
            case "zero": _source.UsedPercent = 0; break;
            case "model-only": _source.General = false; break;
            case "window-reset": _source.WindowReset = At(59); break;
            case "expired-during-read": _source.OnRead = () => _clock.JumpWithoutFiring(60); break;
        }
        var result = await TriggerAsync(60);
        Assert.Empty(_source.Used);
        Assert.Equal(2, _source.Reads);
        Assert.Equal(change == "new-deadline" ? At(180) : null, result.NextAttemptAt);
        if (change == "switched-account")
        {
            Assert.False(result.Enabled);
            Assert.Null(result.LastResult);
        }
    }

    [Theory]
    [InlineData(59, true)]
    [InlineData(60, false)]
    public async Task AutomaticWriteRechecksTheExclusiveDeadlineAfterPreflight(int delay, bool allowed)
    {
        await EnableAsync();
        _source.BeforeWrite = _ =>
        {
            _clock.JumpWithoutFiring(delay);
            return Task.CompletedTask;
        };

        await TriggerAsync(60);

        Assert.Equal(At(60 + delay), _clock.GetUtcNow());
        if (allowed) Assert.Equal("one", Assert.Single(_source.Used));
        else Assert.Empty(_source.Used);
        Assert.Null(_clock.Due);
    }

    [Fact]
    public async Task NewerSnapshotWithNoCreditInvalidatesAutomaticSubmissionOnTheSameAccount()
    {
        await EnableAsync();
        var original = _monitor.AccountGeneration;
        _source.BeforeWrite = token =>
        {
            _source.Credits = [];
            _source.Available = 0;
            return _monitor.RefreshAsync(token);
        };

        await TriggerAsync(60);

        Assert.Same(original, _monitor.AccountGeneration);
        Assert.Equal(3, _source.Reads); // initial, preflight and the newer snapshot
        Assert.Empty(_source.Used);
        Assert.Null(_clock.Due);
    }

    [Fact]
    public async Task AFailedPreflightCannotReuseCachedUsageAndRetriesAreBounded()
    {
        _source.Credits = [Card("a"), Card("b")];
        await EnableAsync();
        _source.FailReads = true;
        var failure = await TriggerAsync(60);
        Assert.Equal(RateLimitResetUseStatus.Failed, failure.LastResult);
        Assert.Empty(_source.Used);
        Assert.Equal(At(65), _clock.Due);

        _source.FailReads = false;
        _source.FailConsumption = true;
        _source.Credits = [Card("b"), Card("a")];
        var retry = await TriggerAsync(5);
        Assert.Equal(At(85), retry.NextAttemptAt);
        await TriggerAsync(20);
        await _monitor.RefreshAsync();
        _clock.FireQueuedCallback();
        Assert.Null(_clock.Due);
        Assert.Equal(["a", "a"], _source.Used);
    }

    [Fact]
    public async Task LostResponsePinsRetriesToOneCardAcrossOverlappingWindowsAndExhaustion()
    {
        _source.Credits = [Card("a", 120), Card("b", 121), Card("later", 240)];
        _source.FailConsumption = true;
        await EnableAsync();
        var first = await TriggerAsync(60);
        Assert.Equal(At(65), first.NextAttemptAt);
        _source.Credits = [Card("b", 121), Card("a", 120), Card("later", 240)];
        await _monitor.RefreshAsync();
        Assert.Equal(At(85), (await TriggerAsync(5)).NextAttemptAt);
        Assert.Equal(At(180), (await TriggerAsync(20)).NextAttemptAt);
        Assert.Equal(["a", "a", "a"], _source.Used);

        _source.FailConsumption = false;
        _clock.JumpWithoutFiring(35);
        _service.Recheck();
        Assert.Equal(At(180), _clock.Due);
        await TriggerAsync(60);
        Assert.Equal(["a", "a", "a", "later"], _source.Used);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OverlapsSurviveAHiddenOrExpiredFirstCardButNotANonOverlappingDeadline(bool timeout)
    {
        _source.TimeoutConsumption = timeout;
        await EnableAsync();
        await TriggerAsync(60);
        _source.Credits = [Card("neighbor", 179), Card("independent", 180)];
        await _monitor.RefreshAsync();
        Assert.Equal(At(120), _clock.Due);
        _clock.JumpWithoutFiring(60);
        _service.Recheck();
        Assert.Equal(At(120), _service.Current.NextAttemptAt);
        _source.TimeoutConsumption = false;
        await TriggerAsync(1);
        Assert.Equal(["one", "independent"], _source.Used);
    }

    [Fact]
    public async Task OverlapSuppressionBelongsToOnlyTheAccountThatMadeTheRequest()
    {
        await EnableAsync();
        _source.FailConsumption = true;
        await TriggerAsync(60);
        _source.Credits = [Card("neighbor", 121)];
        _source.Account = "other";
        _source.FailConsumption = false;
        await EnableAsync();
        await TriggerAsync(1);
        Assert.Equal(["one", "neighbor"], _source.Used);
        _source.Account = "first";
        await _monitor.RefreshAsync();
        Assert.Null(_clock.Due);
    }

    [Theory]
    [InlineData("manual")]
    [InlineData(null)]
    public async Task SuccessfulManualResetSuppressesTheCurrentRoundEvenWhenUsingADifferentCard(string? creditId)
    {
        _source.Credits = [Card("a", 100), Card("b", 121), Card("next", 240), Card("manual", 900)];
        await EnableAsync();
        _clock.JumpWithoutFiring(60);
        var result = await _reset.UseAsync(creditId);
        Assert.Equal(RateLimitResetUseStatus.Reset, result.Status);
        Assert.Equal(At(180), _clock.Due);
        _clock.FireQueuedCallback();
        Assert.Equal(creditId, Assert.Single(_source.Used));
        await TriggerAsync(120);
        Assert.Equal([creditId, "next"], _source.Used);
    }

    [Fact]
    public async Task ManualCountOnlyResetAlsoSuppressesLateArrivingDetailsInTheSameWindow()
    {
        _source.Credits = null;
        await EnableAsync();
        _clock.JumpWithoutFiring(60);
        _source.Credits = [Card("late", 120), Card("next", 360)];
        await _reset.UseAsync(null);
        Assert.Equal(At(300), _clock.Due);
    }

    [Fact]
    public async Task AnOpenSettingsPageCanCancelTheSameAccountEvenBeforeItReceivesTheBusyState()
    {
        await EnableAsync();
        var observed = _service.Current;
        _source.BlockRead = true;
        _clock.Advance(60);
        Assert.True(_service.Current.IsRunning);
        Assert.True(_service.TrySetEnabled(false, observed));
        Assert.False(_service.Current.Enabled);
        await _service.DisposeAsync().AsTask().WaitAsync(Timeout);
        Assert.Empty(_source.Used);
    }

    [Fact]
    public async Task StaleOptOutCannotDisableAnotherAccountOrAReopenedSignIn()
    {
        await EnableAsync();
        var observed = _service.Current;
        _source.Account = "other";
        await EnableAsync();
        Assert.False(_service.TrySetEnabled(false, observed));
        Assert.True(_service.Current.Enabled);
        _source.Account = "first";
        await _monitor.RefreshAsync();
        Assert.False(_service.TrySetEnabled(false, observed));
        Assert.True(_service.Current.Enabled);
    }

    [Fact]
    public async Task EarlyManualRedemptionKeepsOtherCardsWithTheSameFutureDeadlineScheduled()
    {
        _source.Credits = [Card("a", 86400), Card("b", 86400)];
        _source.WindowReset = At(90000);
        await EnableAsync();
        _source.BeforeResponse = _ =>
        {
            _source.Credits = [Card("b", 86400)];
            return Task.CompletedTask;
        };
        await _reset.UseAsync("a");
        Assert.Equal(At(86340), _clock.Due);
        await TriggerAsync(86340);
        Assert.Equal(["a", "b"], _source.Used);
    }

    [Fact]
    public async Task AManualResponseAfterAnAccountChangeOnlyClosesTheOriginalAccountsRound()
    {
        _preferences.TrySetEnabled("other", true);
        await EnableAsync();
        _clock.JumpWithoutFiring(60);
        _source.BeforeResponse = token =>
        {
            _source.Account = "other";
            return _monitor.RefreshAsync(token);
        };
        await _reset.UseAsync(null);
        _source.BeforeResponse = null;
        Assert.Equal(At(60), _service.Current.NextAttemptAt);
        await TriggerAsync(1);
        Assert.Equal([null, "one"], _source.Used);

        _source.Account = "first";
        await _monitor.RefreshAsync();
        Assert.Null(_clock.Due);
    }

    [Fact]
    public async Task CancellationAfterSubmissionKeepsTheOriginalCardPinnedWhenReenabled()
    {
        _source.Credits = [Card("a", 120), Card("b", 121)];
        await EnableAsync();
        var observed = _service.Current;
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _source.BeforeResponse = token =>
        {
            submitted.TrySetResult();
            return Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
        };
        _clock.Advance(60);
        await submitted.Task.WaitAsync(Timeout);
        Assert.True(_service.TrySetEnabled(false, observed));
        _source.BeforeResponse = null;
        var scheduled = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        _service.Changed += state =>
        {
            if (state.Enabled && state.NextAttemptAt is { } due)
            {
                scheduled.TrySetResult(due);
            }
        };
        Assert.True(_service.TrySetEnabled(true, _service.Current));
        Assert.Equal(At(65), await scheduled.Task.WaitAsync(Timeout));
        await TriggerAsync(5);
        Assert.Equal(["a", "a"], _source.Used);
        Assert.Null(_clock.Due);
    }

    [Fact]
    public async Task ReorderedCreditsAndNewlyListedSiblingsCannotChangeTheSelectedCard()
    {
        _source.Credits = [Card("b")];
        await EnableAsync();
        _source.Credits = [Card("a"), Card("b")];
        await TriggerAsync(60);
        Assert.Equal("b", Assert.Single(_source.Used));
        Assert.Null(_clock.Due);
    }

    [Fact]
    public async Task ClockMovingBackDuringPreflightRestoresTheOriginalDeadline()
    {
        await EnableAsync();
        _source.OnRead = () => _clock.JumpWithoutFiring(-15);
        var result = await TriggerAsync(60);
        Assert.Empty(_source.Used);
        Assert.Null(result.LastResult);
        Assert.Equal(At(60), _clock.Due);
        _source.OnRead = null;
        await TriggerAsync(15);
        Assert.Equal("one", Assert.Single(_source.Used));
    }

    [Fact]
    public async Task ClockMovingBackWhileWaitingForTheWriterCannotScheduleAnEarlyRetry()
    {
        await EnableAsync();
        _source.BeforeWrite = _ =>
        {
            _clock.JumpWithoutFiring(-30);
            return Task.CompletedTask;
        };

        await TriggerAsync(60);

        // A five-second retry at t=35 would spend the card 85 seconds before expiry.
        Assert.Equal(At(30), _clock.GetUtcNow());
        Assert.Equal(At(60), _clock.Due);
        _source.BeforeWrite = null;
        _clock.Advance(29);
        Assert.Empty(_source.Used);
        await TriggerAsync(1);
        Assert.Equal("one", Assert.Single(_source.Used));
    }

    [Fact]
    public async Task TimeoutLateInTheFinalMinuteCannotRetryAfterExpiry()
    {
        await EnableAsync();
        _source.TimeoutConsumption = true;
        var result = await TriggerAsync(117);
        Assert.Equal(RateLimitResetUseStatus.TimedOut, result.LastResult);
        Assert.Equal("one", Assert.Single(_source.Used));
        Assert.Null(_clock.Due);
    }

    [Fact]
    public async Task StartupAndWakeCatchUpOnlyWithinTheLastMinute()
    {
        _preferences.TrySetEnabled("first", true);
        _source.Credits = [Card("one"), Card("two", 200)];
        _clock.JumpWithoutFiring(83);
        await _monitor.RefreshAsync();
        await TriggerAsync(1);
        Assert.Equal("one", Assert.Single(_source.Used));
        _clock.JumpWithoutFiring(85);
        _service.Recheck();
        await TriggerAsync(1);
        Assert.Equal(["one", "two"], _source.Used);
    }

    [Fact]
    public async Task WakingAfterExpiryAndAQueuedTimerCannotSpendAnExpiredCard()
    {
        await EnableAsync();
        _clock.JumpWithoutFiring(120);
        _service.Recheck();
        _clock.FireQueuedCallback();
        Assert.Empty(_source.Used);
        Assert.Null(_clock.Due);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualConfirmationBlocksAutomationAndCancellingItResumesTheSchedule(bool accept)
    {
        _source.Credits = [Card("one"), Card("two")];
        await EnableAsync();
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manual = _reset.TryUseAsync("two", _ => confirmation.Task);
        Assert.True(_reset.IsBusy);
        _clock.Advance(61);
        _clock.FireQueuedCallback();
        Assert.Empty(_source.Used);
        confirmation.SetResult(accept);
        await manual.WaitAsync(Timeout);
        if (!accept)
        {
            await TriggerAsync(1);
        }
        Assert.Equal(accept ? "two" : "one", Assert.Single(_source.Used));
        Assert.Null(_clock.Due);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisableOrDisposeCancelsInFlightPreflightAndRejectsManualOverlap(bool dispose)
    {
        await EnableAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _source.OnRead = () => started.TrySetResult();
        _source.BlockRead = true;
        _clock.Advance(60);
        await started.Task.WaitAsync(Timeout);
        Assert.True(_service.Current.IsRunning);
        Assert.Null(await _reset.TryUseAsync(null, null));
        if (!dispose)
        {
            Assert.True(_service.TrySetEnabled(false, _service.Current));
        }
        await _service.DisposeAsync().AsTask().WaitAsync(Timeout);
        Assert.False(_reset.IsBusy);
        Assert.Null(_clock.Due);
        _clock.FireQueuedCallback();
        Assert.Empty(_source.Used);
    }

    private async Task EnableAsync()
    {
        await _monitor.RefreshAsync();
        Assert.True(_service.TrySetEnabled(true, _service.Current));
    }

    private async Task<AutoResetState> TriggerAsync(int seconds)
    {
        var completed = new TaskCompletionSource<AutoResetState>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(AutoResetState state)
        {
            if (!state.IsRunning)
            {
                completed.TrySetResult(state);
            }
        }

        _service.Changed += OnChanged;
        try
        {
            _clock.Advance(seconds);
            return await completed.Task.WaitAsync(Timeout);
        }
        finally
        {
            _service.Changed -= OnChanged;
        }
    }

    public Task InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        await _service.DisposeAsync();
        await _monitor.DisposeAsync();
    }

    private static DateTimeOffset At(int seconds) => DateTimeOffset.UnixEpoch.AddSeconds(seconds);
    private static RateLimitResetCredit Card(string id, int expires = 120) =>
        new(id, "available", At(-10), At(expires), null, null) { IsCodexRateLimitReset = true };

    private sealed class Preferences : IAutoResetPreferenceStore
    {
        private readonly HashSet<string> _enabled = [];
        public bool BlockWrites { get; set; }
        public bool IsEnabled(string accountKey) => _enabled.Contains(accountKey);
        bool? IAutoResetPreferenceStore.IsEnabled(string accountKey) => IsEnabled(accountKey);
        public bool TrySetEnabled(string accountKey, bool enabled)
        {
            if (BlockWrites) return false;
            if (enabled) _enabled.Add(accountKey);
            else _enabled.Remove(accountKey);
            return true;
        }
    }

    // Both services see the same instant but only the automatic timer moves on Advance.
    private sealed class QuotaClock(TimeProvider clock) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();
    }

    private sealed class Source(TimeProvider clock) : IUsageProvider, IRateLimitResetConsumer
    {
        public event EventHandler? RateLimitsChanged;
        public void ChangeAccount() => RateLimitsChanged?.Invoke(this, new UsageAccountChangedEventArgs());
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }
        public string? Account { get; set; } = "first";
        public int Available { get; set; } = 3;
        public RateLimitResetCredit[]? Credits { get; set; } = [Card("one")];
        public List<string?> Used { get; } = [];
        public bool General { get; set; } = true;
        public double UsedPercent { get; set; } = 80;
        public DateTimeOffset WindowReset { get; set; } = At(1800);
        public int Reads { get; private set; }
        public bool FailReads { get; set; }
        public bool BlockRead { get; set; }
        public bool FailConsumption { get; set; }
        public bool TimeoutConsumption { get; set; }
        public Action? OnRead { get; set; }
        public Func<CancellationToken, Task>? BeforeWrite { get; set; }
        public Func<CancellationToken, Task>? BeforeResponse { get; set; }

        public async Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            OnRead?.Invoke();
            if (BlockRead) await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
            if (FailReads) throw new InvalidOperationException("Not available.");
            var window = new UsageWindow("general", UsedPercent, 300, WindowReset);
            var bucket = new UsageLimitBucket("codex", "Codex", General, [window], null, null, null, null);
            var limits = new UsageRateLimits([bucket], null, new ResetCreditSummary(Available, Credits)) { AccountKey = Account };
            return new UsageSnapshot(limits, clock.GetUtcNow());
        }

        async Task<RateLimitResetOutcome> IRateLimitResetConsumer.ConsumeAsync(
            string? creditId, ResetContext context, CancellationToken cancellationToken)
        {
            // Match the transport's final check after waiting for the writer.
            if (BeforeWrite is { } beforeWrite) await beforeWrite(cancellationToken);
            context.BeforeSend?.Invoke();
            return await ConsumeAsync(creditId, cancellationToken);
        }

        public async Task<RateLimitResetOutcome> ConsumeAsync(string? creditId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Used.Add(creditId);
            if (BeforeResponse is { } beforeResponse) await beforeResponse(cancellationToken);
            if (TimeoutConsumption) throw new OperationCanceledException();
            if (FailConsumption) throw new IOException("Response lost.");
            return RateLimitResetOutcome.Reset;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
