using System.Text.Json;
using StellaTide.Application;
using StellaTide.Diagnostics;
using StellaTide.Infrastructure.Codex;
using StellaTide.Domain;

namespace StellaTide.Tests;

public sealed class DisplayedUsageSelectorTests
{
    [Fact]
    public void FiveHourPreferenceSelectsFiveHourWindowWhenWeeklyIsMoreConstrained()
    {
        var fiveHour = new UsageWindow("5h limit", 20, 300, DateTimeOffset.Now.AddHours(2));
        var weekly = new UsageWindow("Weekly limit", 85, 10_080, DateTimeOffset.Now.AddDays(2));
        var snapshot = CreateSnapshot(fiveHour, weekly);

        var selected = DisplayedUsageSelector.Select(snapshot, DisplayedLimitPreference.FiveHour);

        Assert.Same(fiveHour, selected);
    }

    [Fact]
    public void FiveHourPreferenceFallsBackToWeeklyWhenFiveHourWindowIsUnavailable()
    {
        var weekly = new UsageWindow("Weekly limit", 40, 10_080, DateTimeOffset.Now.AddDays(2));
        var snapshot = CreateSnapshot(weekly);

        var selected = DisplayedUsageSelector.Select(snapshot, DisplayedLimitPreference.FiveHour);

        Assert.Same(weekly, selected);
    }

    [Fact]
    public void WeeklyPreferenceSelectsWeeklyWindow()
    {
        var fiveHour = new UsageWindow("5h limit", 85, 300, DateTimeOffset.Now.AddHours(2));
        var weekly = new UsageWindow("Weekly limit", 20, 10_080, DateTimeOffset.Now.AddDays(2));
        var snapshot = CreateSnapshot(fiveHour, weekly);

        var selected = DisplayedUsageSelector.Select(snapshot, DisplayedLimitPreference.Weekly);

        Assert.Same(weekly, selected);
    }

    [Fact]
    public void MostConstrainedPreferenceSelectsWindowWithLowestRemainingPercentage()
    {
        var fiveHour = new UsageWindow("5h limit", 20, 300, DateTimeOffset.Now.AddHours(2));
        var weekly = new UsageWindow("Weekly limit", 85, 10_080, DateTimeOffset.Now.AddDays(2));
        var snapshot = CreateSnapshot(fiveHour, weekly);

        var selected = DisplayedUsageSelector.Select(
            snapshot,
            DisplayedLimitPreference.MostConstrained);

        Assert.Same(weekly, selected);
    }

    [Fact]
    public void WeeklyPreferenceFallsBackToFiveHourWhenWeeklyWindowIsUnavailable()
    {
        var fiveHour = new UsageWindow("5h limit", 20, 300, DateTimeOffset.Now.AddHours(2));
        var snapshot = CreateSnapshot(fiveHour);

        var selected = DisplayedUsageSelector.Select(snapshot, DisplayedLimitPreference.Weekly);

        Assert.Same(fiveHour, selected);
    }

    [Fact]
    public void WeeklyPreferenceResolvesToFiveHourWhenWeeklyWindowIsUnavailable()
    {
        var fiveHour = new UsageWindow("5h limit", 20, 300, DateTimeOffset.Now.AddHours(2));
        var snapshot = CreateSnapshot(fiveHour);

        var resolved = DisplayedUsageSelector.ResolvePreference(
            snapshot,
            DisplayedLimitPreference.Weekly);

        Assert.Equal(DisplayedLimitPreference.FiveHour, resolved);
    }

    [Fact]
    public void DurationPreferenceFallsBackToMostConstrainedAvailableGeneralWindow()
    {
        var daily = new UsageWindow("1d limit", 75, 1_440, DateTimeOffset.Now.AddHours(4));
        var snapshot = CreateSnapshot(daily);

        var selected = DisplayedUsageSelector.Select(snapshot, DisplayedLimitPreference.FiveHour);

        Assert.Same(daily, selected);
    }

    [Fact]
    public void DurationPreferenceResolvesToMostConstrainedWhenNamedWindowsAreUnavailable()
    {
        var daily = new UsageWindow("1d limit", 75, 1_440, DateTimeOffset.Now.AddHours(4));
        var snapshot = CreateSnapshot(daily);

        var resolved = DisplayedUsageSelector.ResolvePreference(
            snapshot,
            DisplayedLimitPreference.FiveHour);

        Assert.Equal(DisplayedLimitPreference.MostConstrained, resolved);
    }

    [Fact]
    public void FiveHourPreferenceIsUnavailableWhenSnapshotHasNoFiveHourWindow()
    {
        var weekly = new UsageWindow("Weekly limit", 40, 10_080, DateTimeOffset.Now.AddDays(2));
        var snapshot = CreateSnapshot(weekly);

        var available = DisplayedUsageSelector.IsAvailable(
            snapshot,
            DisplayedLimitPreference.FiveHour);

        Assert.False(available);
    }

    [Fact]
    public void FiveHourPreferenceResolvesToWeeklyWhenFiveHourWindowIsUnavailable()
    {
        var weekly = new UsageWindow("Weekly limit", 40, 10_080, DateTimeOffset.Now.AddDays(2));
        var snapshot = CreateSnapshot(weekly);

        var resolved = DisplayedUsageSelector.ResolvePreference(
            snapshot,
            DisplayedLimitPreference.FiveHour);

        Assert.Equal(DisplayedLimitPreference.Weekly, resolved);
    }

    [Fact]
    public void FiveHourPreferenceIsPreservedWhenNoFallbackWindowIsAvailable()
    {
        var snapshot = CreateSnapshot();

        var resolved = DisplayedUsageSelector.ResolvePreference(
            snapshot,
            DisplayedLimitPreference.FiveHour);

        Assert.Equal(DisplayedLimitPreference.FiveHour, resolved);
    }

    [Theory]
    [InlineData(300, "5h limit", DisplayedLimitPreference.FiveHour)]
    [InlineData(1440, "1d limit", DisplayedLimitPreference.MostConstrained)]
    [InlineData(10000, "10000m limit", DisplayedLimitPreference.MostConstrained)]
    [InlineData(10079, "10079m limit", DisplayedLimitPreference.MostConstrained)]
    [InlineData(10080, "Weekly limit", DisplayedLimitPreference.Weekly)]
    [InlineData(10081, "10081m limit", DisplayedLimitPreference.MostConstrained)]
    [InlineData(43200, "30d limit", DisplayedLimitPreference.MostConstrained)]
    public void OnlyExactDurationsAreNamedAcrossReadingsSettingsDiagnosticsAndPace(
        int minutes, string label, DisplayedLimitPreference expected)
    {
        var data = JsonSerializer.SerializeToElement(new
        {
            rateLimits = new { primary = new { usedPercent = 20, windowDurationMins = minutes, resetsAt = 500 } }
        });
        var snapshot = new UsageSnapshot(CodexRateLimitsParser.Parse(data), DateTimeOffset.UnixEpoch);
        var actual = Assert.Single(snapshot.GeneralWindows);
        var report = CodexCheck.Summarize(data);
        Assert.Equal(label, actual.Label);
        Assert.Equal(expected, DisplayedUsageSelector.ResolvePreference(snapshot, DisplayedLimitPreference.Weekly));
        Assert.Equal(expected == DisplayedLimitPreference.FiveHour, report.FiveHours);
        Assert.Equal(expected == DisplayedLimitPreference.Weekly, report.Weekly);
        Assert.Equal(expected == DisplayedLimitPreference.MostConstrained, report.Other);
        Assert.Equal(report.Weekly, DisplayedUsageSelector.IsAvailable(snapshot, DisplayedLimitPreference.Weekly));
        Assert.Equal(report.Weekly, WeeklyUsage.From(actual, snapshot.FetchedAt).HasValue);
    }

    private static UsageSnapshot CreateSnapshot(params UsageWindow[] windows) => new(
        new UsageRateLimits(
            [
                new UsageLimitBucket(
                    "codex",
                    "Codex",
                    IsGeneral: true,
                    windows,
                    Credits: null,
                    IndividualLimit: null,
                    ReachedState: null,
                    SpendControlReached: null)
            ],
            "pro",
            ResetCredits: null),
        DateTimeOffset.Now);
}
