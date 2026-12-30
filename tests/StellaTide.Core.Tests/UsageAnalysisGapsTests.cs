using StellaTide.Infrastructure;

namespace StellaTide.Tests;

public sealed class UsageAnalysisGapsTests
{
    [Fact]
    public void OnlyAnAdditionalDistinctDateBeyondTheBoundMakesAllRangesUncertain()
    {
        var gaps = new UsageAnalysisGaps();
        for (var number = 1; number <= 65_536; number++) gaps.Add(DateOnly.FromDayNumber(number));
        gaps.Add(DateOnly.FromDayNumber(1));
        Assert.False(gaps.Undated);
        Assert.Null(gaps.LatestInRange(DateOnly.MinValue, DateOnly.MinValue));
        Assert.Equal(DateOnly.FromDayNumber(1), gaps.LatestInRange(DateOnly.MinValue, DateOnly.FromDayNumber(1)));

        gaps.Prune(DateOnly.FromDayNumber(2));
        gaps.Add(DateOnly.FromDayNumber(65_537));
        Assert.False(gaps.Undated);
        gaps.Add(DateOnly.FromDayNumber(65_538));
        Assert.True(gaps.Undated);
        Assert.Equal(0, gaps.Count);
    }

    [Fact]
    public void AnUndatedGapSurvivesPruningButPreservesTheLatestDateForFileDiscovery()
    {
        var gaps = new UsageAnalysisGaps();
        var day = new DateOnly(2026, 12, 9);
        gaps.Add(day);
        gaps.Add(null);
        Assert.Equal(day, gaps.LastDay);
        gaps.Add(day.AddDays(2));
        gaps.Prune(day.AddDays(1));
        Assert.Equal(day.AddDays(2), gaps.LastDay);
        gaps.Prune(day.AddDays(3));
        Assert.Equal(default, gaps.LastDay);
        Assert.True(gaps.Undated);
        Assert.True(gaps.Any);
    }
}
