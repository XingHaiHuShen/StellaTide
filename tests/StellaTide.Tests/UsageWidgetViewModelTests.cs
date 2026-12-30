using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

public sealed class UsageWidgetViewModelTests
{
    [Theory]
    [InlineData("plus", "Plus")]
    [InlineData("pro", "Pro")]
    [InlineData("prolite", "Pro")]
    [InlineData("  PRO  ", "Pro")]
    [InlineData("team", "Business")]
    [InlineData("unknown", "ChatGPT")]
    [InlineData(null, "ChatGPT")]
    public void SyncedStatusKeepsTheSubscriptionPlan(string? plan, string label)
    {
        var weekly = new UsageWindow("Weekly limit", 45, 10_080, DateTimeOffset.Now.AddDays(3));
        var bucket = new UsageLimitBucket("codex", "Codex", true, [weekly], null, null, null, null);
        var snapshot = new UsageSnapshot(new UsageRateLimits([bucket], plan, null), DateTimeOffset.Now);

        Assert.Equal($"{label} · Synced", UsageWidgetViewModel.FromSnapshot(snapshot, weekly).StatusText);
    }

    [Fact]
    public void PartialQuotaDoesNotMaskLimitWarningsOrSurviveAnOutageOrRecovery()
    {
        var window = new UsageWindow("Weekly limit", 2, 10_080, null);
        var general = new UsageLimitBucket("codex", "Codex", true, [window], null, null, null, true);
        var limits = new UsageRateLimits([general], "plus", null) { HasMalformedWindows = true };
        var view = UsageWidgetViewModel.FromSnapshot(new(limits, DateTimeOffset.Now), window);
        Assert.Contains(Strings.Get("Warning_SpendControlReached"), view.WarningText);
        Assert.Contains(Strings.Get("Warning_PartialQuota"), view.WarningText);
        Assert.Equal("Partial quota", view.StatusText);
        Assert.Equal("Offline", view.Stale("Offline").WarningText);
        var recovered = UsageWidgetViewModel.FromSnapshot(CreateSnapshot(general with { SpendControlReached = false }), window);
        Assert.Null(recovered.WarningText);
        var empty = UsageWidgetViewModel.FromSnapshot(new(limits with { Limits = [] }, DateTimeOffset.Now), null);
        Assert.Equal(Strings.Get("Diagnostics_InvalidReply"), empty.WarningText);
        Assert.Null(empty.HeadlineRemainingPercent);
    }

    [Fact]
    public void FooterDescribesTheReadWhenNoUpdateTimeIsAvailable()
    {
        Assert.Equal("Waiting for sync", UsageWidgetViewModel.Loading().UpdatedText);
        Assert.Equal("Select refresh to retry", UsageWidgetViewModel.Error("Unavailable").UpdatedText);
    }

    [Fact]
    public void ReferenceIsAvailableOnlyForGeneralWeeklyLimits()
    {
        var reset = DateTimeOffset.Now.AddDays(3);
        var weekly = new UsageWindow("Weekly limit", 45, 10_080, reset);
        var snapshot = CreateSnapshot(
            new UsageLimitBucket("codex", "Codex", true,
                [new UsageWindow("5h limit", 20, 300, reset), weekly], null, null, null, null),
            new UsageLimitBucket("model", "Model", false, [weekly], null, null, null, null));

        var model = UsageWidgetViewModel.FromSnapshot(snapshot, weekly);

        Assert.False(model.GeneralLimits[0].HasReference);
        Assert.True(model.GeneralLimits[1].HasReference);
        Assert.False(model.ModelLimits[0].HasReference);
    }

    [Fact]
    public void FromSnapshotUsesMostConstrainedGeneralWindowForHeadline()
    {
        var reset = DateTimeOffset.Now.AddHours(2);
        var snapshot = CreateSnapshot(
            new UsageLimitBucket(
                "codex",
                "Codex",
                IsGeneral: true,
                [
                    new UsageWindow("5h limit", 20, 300, reset),
                    new UsageWindow("Weekly limit", 85, 10_080, reset.AddDays(2))
                ],
                Credits: null,
                IndividualLimit: null,
                ReachedState: null,
                SpendControlReached: null));

        var viewModel = UsageWidgetViewModel.FromSnapshot(
            snapshot,
            snapshot.MostConstrainedWindow);

        Assert.Equal("15%", viewModel.HeadlineRemainingText);
        Assert.Equal("Weekly limit remaining", viewModel.HeadlineLabel);
        Assert.Equal(15, viewModel.HeadlineRemainingPercent);
        Assert.Equal(2, viewModel.GeneralLimits.Count);
    }

    [Fact]
    public void FromSnapshotUsesDisplayedWindowForHeadline()
    {
        var reset = DateTimeOffset.Now.AddHours(2);
        var fiveHour = new UsageWindow("5h limit", 20, 300, reset);
        var snapshot = CreateSnapshot(
            new UsageLimitBucket(
                "codex",
                "Codex",
                IsGeneral: true,
                [
                    fiveHour,
                    new UsageWindow("Weekly limit", 85, 10_080, reset.AddDays(2))
                ],
                Credits: null,
                IndividualLimit: null,
                ReachedState: null,
                SpendControlReached: null));

        var viewModel = UsageWidgetViewModel.FromSnapshot(snapshot, fiveHour);

        Assert.Equal("80%", viewModel.HeadlineRemainingText);
        Assert.Equal("5h limit remaining", viewModel.HeadlineLabel);
        Assert.Equal(80, viewModel.HeadlineRemainingPercent);
        Assert.Equal(reset, viewModel.HeadlineResetsAt);
    }

    [Fact]
    public void FromSnapshotLabelsPreviewUsage()
    {
        var window = new UsageWindow("5h limit", 20, 300, DateTimeOffset.Now.AddHours(2));
        var snapshot = new UsageSnapshot(
            new UsageRateLimits(
                [
                    new UsageLimitBucket(
                        "codex",
                        "Codex",
                        IsGeneral: true,
                        [window],
                        Credits: null,
                        IndividualLimit: null,
                        ReachedState: null,
                        SpendControlReached: null)
                ],
                "preview",
                ResetCredits: null),
            DateTimeOffset.Now);

        var viewModel = UsageWidgetViewModel.FromSnapshot(snapshot, window);

        Assert.Equal("Preview · Synced", viewModel.StatusText);
    }

    [Fact]
    public void FromSnapshotFormatsUpdatedTimeUsingPreference()
    {
        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        var window = new UsageWindow("5h limit", 20, 300, null);
        var snapshot = new UsageSnapshot(
            new UsageRateLimits(
                [new UsageLimitBucket(
                    "codex",
                    "Codex",
                    IsGeneral: true,
                    [window],
                    Credits: null,
                    IndividualLimit: null,
                    ReachedState: null,
                    SpendControlReached: null)],
                "pro",
                ResetCredits: null),
            new DateTimeOffset(2030, 8, 31, 14, 5, 9, TimeSpan.Zero));

        var viewModel = UsageWidgetViewModel.FromSnapshot(
            snapshot,
            window,
            TimeFormatPreference.TwelveHour);

        Assert.Equal("Updated 2:05:09 PM", viewModel.UpdatedText);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = previousCulture; }
    }

    [Fact]
    public void FailedRefreshPreservesAmountsAndTimestampWithAVisibleWarning()
    {
        var window = new UsageWindow("5h limit", 20, 300, null);
        var snapshot = CreateSnapshot(new UsageLimitBucket("codex", "Codex", true, [window], null, null, null, null));
        var live = UsageWidgetViewModel.FromSnapshot(snapshot, window);
        var stale = live.Stale("Connection timed out");
        Assert.Equal(live.HeadlineRemainingPercent, stale.HeadlineRemainingPercent);
        Assert.Equal(live.UpdatedText, stale.UpdatedText);
        Assert.Equal(live.GeneralLimits, stale.GeneralLimits);
        Assert.Equal("Connection timed out", stale.WarningText);
        Assert.Contains("last reading", stale.StatusText, StringComparison.OrdinalIgnoreCase);
        Assert.Null(stale.ResetCredits);
    }

    [Fact]
    public void FromSnapshotKeepsModelSpecificLimitsOutOfGeneralList()
    {
        var snapshot = CreateSnapshot(
            new UsageLimitBucket(
                "codex",
                "Codex",
                IsGeneral: true,
                [new UsageWindow("Weekly limit", 25, 10_080, null)],
                Credits: null,
                IndividualLimit: null,
                ReachedState: null,
                SpendControlReached: null),
            new UsageLimitBucket(
                "codex_bengalfox",
                "GPT-5.3-Codex-Spark",
                IsGeneral: false,
                [new UsageWindow("Weekly limit", 90, 10_080, null)],
                Credits: null,
                IndividualLimit: null,
                ReachedState: null,
                SpendControlReached: null));

        var viewModel = UsageWidgetViewModel.FromSnapshot(
            snapshot,
            snapshot.MostConstrainedWindow);

        Assert.Single(viewModel.GeneralLimits);
        var modelLimit = Assert.Single(viewModel.ModelLimits);
        Assert.Contains("GPT-5.3-Codex-Spark", modelLimit.Label, StringComparison.Ordinal);
    }

    private static UsageSnapshot CreateSnapshot(params UsageLimitBucket[] limits) => new(
        new UsageRateLimits(limits, "pro", ResetCredits: null),
        DateTimeOffset.Now);
}
