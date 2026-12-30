using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Settings;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

public sealed class WindowsResetValidationTests : IAsyncDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;
    private readonly ResetTestClock _clock = new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    private readonly Session _session = new();
    private readonly UsageMonitor _monitor;
    private readonly RateLimitResetUseCase _reset;
    private readonly string _journal;

    public WindowsResetValidationTests()
    {
        _session.Reading = Reading();
        _monitor = new UsageMonitor(new CodexUsageProvider(_session));
        _journal = Path.Combine(_directory, "attempts.json");
        _reset = new(new CodexRateLimitResetConsumer(_session, new RateLimitResetAttemptStore(_journal, null, _clock)),
            _monitor);
    }

    private JsonElement Reading(string variant = "valid")
    {
        var now = _clock.GetUtcNow().ToUnixTimeSeconds();
        var card = new
        {
            id = "original", status = "available", grantedAt = now - (variant == "new" ? 3 : 30),
            expiresAt = now + (variant == "expiry" ? 900 : 50),
            resetType = variant == "type" ? "other" : "codexRateLimits"
        };
        object[]? cards = variant switch
        {
            "duplicate" => [card, card with { expiresAt = now + 900 }],
            "incomplete" => [card, new { card.id, status = "used" }],
            "missing" => [card with { id = "replacement" }],
            "count" => null,
            _ => [card]
        };
        object? secondary = variant switch
        {
            "bad-window" => new { usedPercent = "37" },
            "bad-duration" or "bad-time" or "overflow" or "past" =>
                new { usedPercent = 2, windowDurationMins = 10_080, resetsAt = now + 600 },
            _ => null
        };
        Dictionary<string, object>? buckets = null;
        if (variant is "conflict" or "conflict-first")
        {
            var general = new { primary = new { usedPercent = 0, windowDurationMins = 300 } };
            var alias = new { limitId = "codex", primary = new { usedPercent = 65, windowDurationMins = 300 } };
            buckets = variant == "conflict-first"
                ? new() { ["model"] = alias, ["codex"] = general }
                : new() { ["codex"] = general, ["model"] = alias };
        }
        return JsonSerializer.SerializeToElement(new
        {
            accountId = "example",
            rateLimitsByLimitId = buckets,
            rateLimits = new { primary = new
            {
                usedPercent = variant == "overflow" ? 101 : 30,
                windowDurationMins = variant == "bad-duration" ? (object)"invalid" : 300,
                resetsAt = variant == "bad-time" ? (object)"invalid" : variant == "past" ? now - 1 : now + 600
            }, secondary },
            rateLimitResetCredits = new { availableCount = variant == "partial" ? 2 : 1, credits = cards }
        });
    }

    [Theory]
    [InlineData("bad-duration", true)]
    [InlineData("bad-time", true)]
    [InlineData("overflow", true)]
    [InlineData("bad-window", true)]
    [InlineData("conflict", true)]
    [InlineData("conflict-first", true)]
    [InlineData("conflict", false)]
    [InlineData("past", true)]
    [InlineData("valid", true)]
    [InlineData("incomplete", false)]
    [InlineData("duplicate", false)]
    [InlineData("bad-window", false)]
    [InlineData("bad-duration", false)]
    [InlineData("bad-time", false)]
    [InlineData("overflow", false)]
    public async Task AutomaticUseRequiresVerifiedGeneralUsageAndAnUnambiguousCard(string variant, bool atPreflight)
    {
        if (!atPreflight) _session.Reading = Reading(variant);
        await using var service = new AutoResetService(_monitor, _reset, null, _clock);
        await _monitor.RefreshAsync();
        Assert.True(service.TrySetEnabled(true, service.Current));
        if (!atPreflight)
        {
            Assert.Null(service.Current.NextAttemptAt);
        }
        else
        {
            Assert.NotNull(service.Current.NextAttemptAt);
            _session.Reading = Reading(variant);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Changed += state =>
            {
                if (!state.IsRunning && state.LastResult.HasValue) finished.TrySetResult();
            };
            _clock.Advance(1);
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(variant is "valid" or "past" ? 1 : 0, _session.Sends);
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("revoked")]
    [InlineData("before-grant")]
    public async Task AutomaticWriteRejectsAStalePreflightAfterSavingTheKey(string change)
    {
        _session.Reading = Reading("new");
        await using var service = new AutoResetService(_monitor, _reset, null, _clock);
        await _monitor.RefreshAsync();
        Assert.True(service.TrySetEnabled(true, service.Current));
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Changed += state =>
        {
            if (!state.IsRunning && state.LastResult.HasValue) finished.TrySetResult();
        };
        var reached = false;
        _session.WaitingForWriter = () =>
        {
            reached = File.Exists(_journal);
            if (change == "before-grant") _clock.JumpWithoutFiring(-5);
            else
            {
                _session.Reading = change == "failure" ? JsonElement.Parse("null") : Reading("missing");
                Assert.True(_monitor.RefreshAsync().IsCompletedSuccessfully);
            }
        };
        _clock.Advance(1);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(reached);
        Assert.Equal(RateLimitResetUseStatus.TimedOut, service.Current.LastResult);
        Assert.Equal(0, _session.Sends);
        Assert.Equal("[]", File.ReadAllText(_journal));
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("type")]
    [InlineData("missing")]
    [InlineData("conflict")]
    [InlineData("conflict-first")]
    [InlineData("duplicate")]
    [InlineData("bad-window")]
    [InlineData("bad-duration")]
    [InlineData("bad-time")]
    [InlineData("overflow")]
    [InlineData("past")]
    [InlineData("valid")]
    public async Task ManualConfirmationPinsTheOfferedCard(string variant)
    {
        await _monitor.RefreshAsync();
        var result = await _reset.TryUseAsync("original", _ =>
        {
            _session.Reading = Reading(variant);
            return Task.FromResult(true);
        });
        var allowed = variant is "valid" or "past";
        Assert.Equal(allowed ? 1 : 0, _session.Sends);
        Assert.Equal(allowed ? RateLimitResetUseStatus.Reset : RateLimitResetUseStatus.NoCredit, result?.Status);
    }

    [Fact]
    public async Task AStaleDisplayedRowCannotBeReplacedWithAReissuedCardBeforeConfirmation()
    {
        UsageSnapshot? snapshot = null;
        _monitor.SnapshotUpdated += value => snapshot = value;
        await _monitor.RefreshAsync();
        var view = UsageWidgetViewModel.FromSnapshot(snapshot!, snapshot!.GeneralWindows[0]);
        var row = Assert.Single(view.ResetCredits!.Credits);
        Assert.NotNull(row.SelectedCredit);
        _session.Reading = Reading("expiry");
        await _monitor.RefreshAsync();
        var result = await _reset.TryUseAsync(row.CreditId, _ => Task.FromResult(true),
            new ResetContext(row.AccountKey) { SelectedCredit = row.SelectedCredit }, CancellationToken.None);
        Assert.Equal(RateLimitResetUseStatus.NoCredit, result?.Status);
        Assert.Equal(0, _session.Sends);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("revoked")]
    [InlineData("before-grant")]
    public async Task ManualWriteRechecksTheCardAfterPersistingTheKey(string variant)
    {
        await _monitor.RefreshAsync();
        _session.WaitingForWriter = () =>
        {
            Assert.True(File.Exists(_journal));
            if (variant == "revoked")
            {
                _session.Reading = Reading("missing");
                Assert.True(_monitor.RefreshAsync().IsCompletedSuccessfully);
            }
            else _clock.JumpWithoutFiring(variant == "expired" ? 50 : -31);
        };

        var result = await _reset.UseAsync("original");
        Assert.Equal(RateLimitResetUseStatus.NoCredit, result.Status);
        Assert.Equal(0, _session.Sends);
        Assert.Equal("[]", File.ReadAllText(_journal));
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("empty", false)]
    [InlineData("model", false)]
    [InlineData("partial", false)]
    [InlineData("expired", false)]
    [InlineData("weekly", true)]
    public async Task ManualPreflightRequiresACurrentGeneralWindowEvenWithVerifiedCredits(string mode, bool allowed)
    {
        foreach (var countOnly in new[] { false, true })
        {
            var original = Reading(countOnly ? "count" : "valid");
            _session.Reading = original;
            await _monitor.RefreshAsync();
            var reply = new Dictionary<string, object>
            {
                ["accountId"] = original.GetProperty("accountId"),
                ["rateLimitResetCredits"] = original.GetProperty("rateLimitResetCredits")
            };
            var weekly = new { usedPercent = 0, windowDurationMins = 10_080 };
            if (mode != "missing") reply["rateLimits"] = mode switch
            {
                "empty" => new { },
                "model" => new { limitId = "model", primary = weekly },
                "partial" => new { primary = new { usedPercent = "invalid" }, secondary = weekly },
                "expired" => new { secondary = new { usedPercent = 1, resetsAt = 10 } },
                _ => new { secondary = weekly }
            };
            var sent = _session.Sends;
            var result = await _reset.TryUseAsync(countOnly ? null : "original", _ =>
            {
                _session.Reading = JsonSerializer.SerializeToElement(reply);
                return Task.FromResult(true);
            });
            Assert.Equal(allowed ? 1 : 0, _session.Sends - sent);
            Assert.Equal(allowed ? RateLimitResetUseStatus.Reset : RateLimitResetUseStatus.NoCredit, result?.Status);
            if (!allowed) Assert.False(File.Exists(_journal));
        }
    }

    [Theory]
    [InlineData("count", true)]
    [InlineData("partial", true)]
    [InlineData("incomplete", false)]
    [InlineData("duplicate", false)]
    [InlineData("type", false)]
    [InlineData("valid", false)]
    public async Task OnlyVerifiedMissingDetailsOfferServerSelection(string variant, bool allowed)
    {
        _session.Reading = Reading(variant);
        UsageSnapshot? snapshot = null;
        _monitor.SnapshotUpdated += value => snapshot = value;
        await _monitor.RefreshAsync();
        var current = Assert.IsType<UsageSnapshot>(snapshot);
        var view = UsageWidgetViewModel.FromSnapshot(current, current.GeneralWindows[0]);
        Assert.Equal(allowed, view.ResetCredits!.Credits.Any(row => row.CreditId is null));
        if (variant is "incomplete" or "duplicate" or "type") Assert.Empty(view.ResetCredits.Credits);
        var result = await _reset.UseAsync(null);
        Assert.Equal(allowed ? RateLimitResetUseStatus.Reset : RateLimitResetUseStatus.NoCredit, result.Status);
        Assert.Equal(allowed ? 1 : 0, _session.Sends);
    }

    public async ValueTask DisposeAsync()
    {
        await _monitor.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    private sealed class Session : ICodexAppServerSession
    {
        public JsonElement Reading { get; set; }
        public Action? WaitingForWriter { get; set; }
        public int Sends { get; private set; }
        public event EventHandler<string>? NotificationReceived { add { } remove { } }
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }
        public Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken cancellationToken)
        {
            Assert.Equal("account/rateLimits/read", method);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Reading);
        }

        Task<JsonElement> ICodexAppServerSession.RequestGuardedAsync(
            string method, object parameters, Action beforeSend, CancellationToken cancellationToken)
        {
            Assert.Equal("account/rateLimitResetCredit/consume", method);
            WaitingForWriter?.Invoke();
            beforeSend();
            Sends++;
            return Task.FromResult(JsonSerializer.SerializeToElement(new { outcome = "reset" }));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
