using StellaTide.Domain;

namespace StellaTide.Tests;

public sealed class WeeklyUsageTests
{
    private static readonly DateTimeOffset Reset = new(2030, 1, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly UsageWindow Week = new("Weekly", 3, 10_080, Reset);

    [Fact]
    public void EveryHalfPointRoundsToEvenAndAdjacentTicksRemainDistinct()
    {
        const long halfPointTicks = 7 * TimeSpan.TicksPerDay / 200;
        var start = Reset.AddDays(-7);
        for (var lower = 0; lower < 100; lower++)
        {
            var now = start.AddTicks((2 * lower + 1) * halfPointTicks);
            var pace = WeeklyUsage.From(Week, now)!.Value;
            Assert.Equal(lower + 0.5, pace.ReferenceUsedPercent);
            Assert.Equal(99.5 - lower, pace.ReferenceRemainingPercent);
            Assert.Equal(lower + lower % 2, pace.RoundedReferenceUsedPercent);
            Assert.Equal(lower, WeeklyUsage.From(Week, now.AddTicks(-1))!.Value.RoundedReferenceUsedPercent);
            Assert.Equal(lower + 1, WeeklyUsage.From(Week, now.AddTicks(1))!.Value.RoundedReferenceUsedPercent);
        }
    }

    [Theory]
    [InlineData(3, 9_828, 3, 2, -1)]
    [InlineData(33, 6_804, 33, 32, -1)]
    [InlineData(2.5, 9_828, 2, 2, 0)]
    [InlineData(3.5, 9_828, 4, 2, -2)]
    [InlineData(49.5, 5_040, 50, 50, 0)]
    [InlineData(-1, 20_160, 0, 0, 0)]
    [InlineData(101, 0, 100, 100, 0)]
    [InlineData(40, 5_040, 40, 50, 10)]
    public void MarginUsesTheTwoRoundedPercentagesAcrossTimeZones(
        double used, int minutesLeft, int actual, int reference, int margin)
    {
        var now = Reset.AddMinutes(-minutesLeft).ToOffset(TimeSpan.FromHours(8));
        var usage = WeeklyUsage.From(Week with { UsedPercent = used }, now)!.Value;
        Assert.Equal(actual, usage.RoundedUsedPercent);
        Assert.Equal(reference, usage.RoundedReferenceUsedPercent);
        Assert.Equal(margin, usage.Margin);
    }

    [Fact]
    public void ReferenceRequiresAnExactWeekAFiniteReadingAndAnUnexpiredReset()
    {
        Assert.Null(WeeklyUsage.From(Week with { WindowDurationMinutes = 10_000 }, Reset));
        Assert.Null(WeeklyUsage.From(Week with { WindowDurationMinutes = 300 }, Reset));
        Assert.Null(WeeklyUsage.From(Week with { WindowDurationMinutes = null }, Reset));
        Assert.Null(WeeklyUsage.From(Week with { ResetsAt = null }, Reset));
        Assert.Null(WeeklyUsage.From(Week with { UsedPercent = double.NaN }, Reset));
        Assert.Null(WeeklyUsage.From(Week with { UsedPercent = double.PositiveInfinity }, Reset));
        Assert.Null(WeeklyUsage.From(Week, Reset.AddTicks(1)));
    }
}
