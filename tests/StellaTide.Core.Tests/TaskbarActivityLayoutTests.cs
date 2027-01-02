using StellaTide.Application;
using StellaTide.Views.Controls;
using Point = StellaTide.Views.Controls.TaskbarActivityLayout.Point;
using Ring = StellaTide.Views.Controls.TaskbarActivityLayout.Ring;

namespace StellaTide.Tests;

public sealed class TaskbarActivityLayoutTests
{
    [Fact]
    public void IdleDotAndAllSessionPatternsShareTheSameCenter()
    {
        var idle = Assert.Single(TaskbarActivityLayout.Create(0));
        Assert.Equal(new Point(8, 8), idle.Position);
        for (var count = 1; count <= TaskbarActivityLayout.MaximumDots; count++)
        {
            var dots = TaskbarActivityLayout.Create(count);
            Assert.Equal(idle.Position.X, dots.Average(dot => dot.Position.X), 6);
            Assert.Equal(idle.Position.Y, dots.Average(dot => dot.Position.Y), 6);
        }
    }

    [Fact]
    public void EveryPatternFitsTheSixteenDipSlotWithDistinctDots()
    {
        Assert.Equal(25, TaskbarActivityLayout.MaximumDots);
        Assert.Empty(TaskbarActivityLayout.Create(26));
        Assert.Empty(TaskbarActivityLayout.Create(100));
        for (var count = 1; count <= 25; count++)
        {
            var dots = TaskbarActivityLayout.Create(count);
            Assert.Equal(count, dots.Length);
            for (var i = 0; i < dots.Length; i++)
            {
                var dot = dots[i];
                var radius = dot.Diameter / 2;
                Assert.InRange(dot.Position.X, radius, 16 - radius);
                Assert.InRange(dot.Position.Y, radius, 16 - radius);
                foreach (var other in dots.Take(i))
                {
                    var gap = other.Position.DistanceTo(dot.Position) - radius - other.Diameter / 2;
                    Assert.True(gap > 0.85, $"Count {count}, gap {gap}");
                }
            }
        }
    }

    [Theory]
    [InlineData(9, 0, 8)]
    [InlineData(10, 2, 8)]
    [InlineData(11, 2, 8)]
    [InlineData(12, 3, 8)]
    [InlineData(13, 4, 8)]
    [InlineData(19, 6, 12)]
    [InlineData(20, 6, 13)]
    [InlineData(21, 7, 13)]
    [InlineData(22, 7, 14)]
    [InlineData(23, 8, 14)]
    [InlineData(24, 8, 15)]
    [InlineData(25, 8, 16)]
    public void PatternsFillFromTheCenterClockwise(int count, int inner, int outer)
    {
        var dots = TaskbarActivityLayout.Create(count);
        Assert.Equal(inner, dots.Count(d => d.Ring == Ring.Inner));
        Assert.Equal(outer, dots.Count(d => d.Ring == Ring.Outer));
        if (count != 10)
        {
            Assert.Equal(new Point(8, 8), dots[0].Position);
        }
        else
        {
            Assert.True(dots[0].Position.Y > 8);
        }
        Assert.Equal(8, dots[1].Position.X, 6);
        Assert.True(dots[1].Position.Y < 8);
        var center = new Point(8, 8);
        for (var i = 1; i < dots.Length; i++)
        {
            if (dots[i].Ring == dots[i - 1].Ring)
            {
                var size = dots[i].Ring == Ring.Inner ? inner : outer;
                var angle = Angle(dots[i].Position) - Angle(dots[i - 1].Position);
                Assert.Equal(360d / size, (angle + 360) % 360, 6);
            }
        }

        double Angle(Point p) => Math.Atan2(p.Y - center.Y, p.X - center.X) * 180 / Math.PI;
    }

    [Fact]
    public void ListAndDotsKeepTheSameIdentityOrderAndSkipInterruptedOrDuplicateSessions()
    {
        CodexSessionActivity[] sessions = [
            new("r1", "1", CodexTurnStatus.Running),
            new("gone", "1", CodexTurnStatus.Interrupted),
            new("f", "1", CodexTurnStatus.Failed),
            new("q1", "1", CodexTurnStatus.WaitingForAnswer),
            new("a1", "1", CodexTurnStatus.WaitingForApproval),
            new("q2", "1", CodexTurnStatus.WaitingForAnswer),
            new("r2", "1", CodexTurnStatus.Running),
            new("a2", "1", CodexTurnStatus.WaitingForApproval),
            new("r1", "2", CodexTurnStatus.Completed)
        ];
        var ordered = TaskbarActivityLayout.OrderedSessions(sessions);
        Assert.Equal(["a1", "q1", "f", "q2", "a2", "r1", "r2"], ordered.Select(s => s.SessionId));
        Assert.Equal(ordered.Select(s => s.Status), TaskbarActivityLayout.Order(sessions, out var visible));
        Assert.Equal(["r1", "f", "q1", "a1", "q2", "r2", "a2"], visible.Select(s => s.SessionId));
        Assert.Equal("r1", sessions[0].SessionId);
    }

    [Fact]
    public void AnUnclassifiedRequestSharesTheQuestionDotAndKeepsItsOwnLabel()
    {
        CodexSessionActivity[] sessions = [
            new("error", "a", CodexTurnStatus.Failed),
            new("side", "b", CodexTurnStatus.WaitingForAction, SideChat: true),
            new("approval", "c", CodexTurnStatus.WaitingForApproval)
        ];
        Assert.Equal([CodexTurnStatus.WaitingForApproval, CodexTurnStatus.WaitingForAnswer, CodexTurnStatus.Failed],
            TaskbarActivityLayout.Order(sessions, out var visible));
        Assert.Equal(CodexTurnStatus.WaitingForAction, visible[1].Status);
    }

    [Fact]
    public void WaveIsStaggeredByRunningCountAndNeverPulsesANonRunningNumber()
    {
        Assert.False(TaskbarActivityLayout.HasWave(0, 0));
        Assert.False(TaskbarActivityLayout.HasWave(25, 0));
        Assert.True(TaskbarActivityLayout.HasWave(25, 1));
        Assert.False(TaskbarActivityLayout.HasWave(26, 25));
        Assert.True(TaskbarActivityLayout.HasWave(26, 26));
        const long time = 4_200_000_000;
        long phase = TaskbarActivityLayout.WavePhase(time, 0, 3);
        Assert.Equal(phase, TaskbarActivityLayout.WavePhase(time + 2100, 0, 3));
        Assert.Equal(phase - 700, TaskbarActivityLayout.WavePhase(time, 1, 3));
        Assert.Equal(phase - 1400, TaskbarActivityLayout.WavePhase(time, 2, 3));
    }

    [Theory]
    [InlineData(CodexTurnStatus.Running, 0x202124, 0xF2F2F2)]
    [InlineData(CodexTurnStatus.WaitingForApproval, 0x783FCA, 0xC7A2FF)]
    [InlineData(CodexTurnStatus.WaitingForAnswer, 0x007387, 0x42E5ED)]
    [InlineData(CodexTurnStatus.Unknown, 0xBF6500, 0xFFAD3B)]
    [InlineData(CodexTurnStatus.Completed, 0x168247, 0x59D98E)]
    [InlineData(CodexTurnStatus.Failed, 0xD52E40, 0xFF737D)]
    public void MenuAndTaskbarChooseTheSameColors(CodexTurnStatus status, int light, int dark)
    {
        Assert.Equal(light, TaskbarActivityLayout.Color(status, dark: false));
        Assert.Equal(dark, TaskbarActivityLayout.Color(status, dark: true));
    }

    [Fact]
    public void AddingOrRemovingASessionPreservesNearbySlots()
    {
        for (var n = 8; n < 25; n++)
        {
            var before = TaskbarActivityLayout.Create(n);
            var after = TaskbarActivityLayout.Create(n + 1);
            var grow = TaskbarActivityLayout.Match(before, after);
            var shrink = TaskbarActivityLayout.Match(after, before);
            Assert.Single(grow, index => index == -1);
            Assert.Equal(n, grow.Where(index => index >= 0).Distinct().Count());
            Assert.DoesNotContain(-1, shrink);
            Assert.Equal(n, shrink.Distinct().Count());
            if (n >= 11)
            {
                Assert.Equal(0, grow[0]);
                Assert.Equal(0, shrink[0]);
            }
        }
    }

    [Fact]
    public void ApprovalTakesTheFirstPositionWithoutResortingOtherSpecialStatuses()
    {
        var states = TaskbarActivityLayout.Order([
            new("a", "1", CodexTurnStatus.Running),
            new("b", "1", CodexTurnStatus.Failed),
            new("c", "1", CodexTurnStatus.Completed),
            new("d", "1", CodexTurnStatus.WaitingForApproval),
            new("e", "1", CodexTurnStatus.Unknown),
            new("f", "1", CodexTurnStatus.WaitingForApproval)
        ], out _);
        Assert.Equal([
            CodexTurnStatus.WaitingForApproval, CodexTurnStatus.Failed, CodexTurnStatus.Completed,
            CodexTurnStatus.Unknown, CodexTurnStatus.WaitingForApproval, CodexTurnStatus.Running
        ], states);
    }

    [Fact]
    public void FirstQuestionFollowsTheFirstApprovalOrLeadsWhenNoApprovalIsPending()
    {
        CodexSessionActivity[] sessions = [
            new("a", "1", CodexTurnStatus.Running),
            new("b", "1", CodexTurnStatus.Completed),
            new("c", "1", CodexTurnStatus.WaitingForAnswer),
            new("d", "1", CodexTurnStatus.Failed),
            new("e", "1", CodexTurnStatus.WaitingForAnswer),
            new("f", "1", CodexTurnStatus.WaitingForApproval),
            new("g", "1", CodexTurnStatus.WaitingForApproval)
        ];
        Assert.Equal([
            CodexTurnStatus.WaitingForApproval, CodexTurnStatus.WaitingForAnswer,
            CodexTurnStatus.Completed, CodexTurnStatus.Failed, CodexTurnStatus.WaitingForAnswer,
            CodexTurnStatus.WaitingForApproval, CodexTurnStatus.Running
        ], TaskbarActivityLayout.Order(sessions, out _));
        Assert.Equal([
            CodexTurnStatus.WaitingForAnswer, CodexTurnStatus.Completed, CodexTurnStatus.Failed,
            CodexTurnStatus.WaitingForAnswer, CodexTurnStatus.Running
        ], TaskbarActivityLayout.Order(sessions[..5], out _));
    }
}
