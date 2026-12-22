using StellaTide.Application;
using StellaTide.Diagnostics;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Mac.Views;
using StellaTide.MacCheck;

namespace StellaTide.Mac.Tests;

public sealed class QuotaPanelTests
{
    private const string Private = "synthetic-private-value";
    private static readonly DateTimeOffset Now = new(2030, 1, 2, 12, 0, 0, TimeSpan.Zero);
    private static readonly UsageWindow Five = new(Private, 27.8, 300, Now.AddSeconds(35));
    private static readonly UsageWindow Week = new(Private, 65, 10_080, Now.AddDays(3.5));

    private static Reading Read(params UsageWindow[] windows)
    {
        UsageLimitBucket general = new("codex", Private, true, windows, null, null, null, null);
        UsageRateLimits limits = new([general], Private, null) { AccountKey = Private };
        return new(new UsageSnapshot(limits, Now.AddMinutes(-2)), Refreshing: false);
    }

    private static CheckReport Error(CheckResult result) => new(CheckReport.CurrentFormat,
        Program.VersionNumber, new Version(15, 0), CliSource.Homebrew, true, false, false, false,
        Stage: CheckStage.Quota, Result: result, InitializeMs: 20, QuotaMs: 300);

    private static Control Button(PanelLayout layout, Command action) =>
        Assert.Single(layout.Parts.OfType<Control>(), control => control.Action == action);

    [Theory]
    [InlineData("pro", "Pro", false)]
    [InlineData("plus", "Plus", true)]
    [InlineData("pro", "Pro", true)]
    [InlineData(null, "", false)]
    public void ReturnedWindowsDecideDisplayRegardlessOfPlan(string? plan, string name, bool both)
    {
        var snapshot = (both ? Read(Five, Week) : Read(Week)).Snapshot!;
        var reading = new Reading(snapshot with { RateLimits = snapshot.RateLimits with { PlanType = plan } },
            Refreshing: false);
        var panel = QuotaPanel.From(reading, MenuMode.FiveHours, Now);

        Assert.Equal(name, panel.Plan);
        Assert.Equal(both ? "72%" : "35%", panel.Title);
        Assert.Equal(both, panel.Options.Contains(MenuMode.FiveHours));
        Assert.Equal(both ? 2 : 1, panel.Rows.Length);
        Assert.Empty(panel.Warning);
        Assert.DoesNotContain(Private, panel.Tooltip);
    }

    [Fact]
    public void MonitorDeadlineKeepsLastQuotaButNeverExportsAnEarlierReport()
    {
        var success = Error(CheckResult.Ready) with { Weekly = true };
        var previous = Read(Week) with { Report = success };
        foreach (var old in new[] { success, Error(CheckResult.Disconnected), null })
        {
            var timedOut = previous.Failure(old, new UsageRefreshError("Error_ResponseTimeout"));
            Assert.Same(previous.Snapshot, timedOut.Snapshot);
            Assert.Null(timedOut.Report);
            Assert.Equal(CheckResult.TimedOut, timedOut.Error);
            var panel = QuotaPanel.From(timedOut, MenuMode.Weekly, Now);
            Assert.Equal("35% !", panel.Title);
            Assert.NotEmpty(panel.Warning);
            var settings = PanelLayout.Build(panel, timedOut, true, null, false);
            Assert.Contains(settings.Parts.OfType<Caption>(), label => label.Value == "Request.TimedOut");
            Assert.False(Button(settings, Command.Export).Enabled);
        }
        var internalTimeout = previous.Failure(Error(CheckResult.TimedOut));
        Assert.Equal(CheckResult.TimedOut, internalTimeout.Report?.Result);
        Assert.Null(previous.Failure(success).Report);
    }

    [Fact]
    public void BundledImagesStringsAndNativeStructsAreAvailableToTheMenu()
    {
        foreach (bool template in new[] { false, true })
        {
            var png = BrandIcon.Png(template);
            Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
            Assert.Equal(new byte[] { 0, 0, 0, 64, 0, 0, 0, 64 }, png[16..24]);
        }
        var zh = System.Globalization.CultureInfo.GetCultureInfo("zh-CN");
        Assert.Contains("重置", Strings.GetForCulture("Usage_ResetUnavailable", zh));
        Assert.Equal(16, System.Runtime.InteropServices.Marshal.SizeOf<Pair>());
        Assert.Equal(32, System.Runtime.InteropServices.Marshal.SizeOf<Rect>());
    }

    [Fact]
    public void MenuShowsRemainingQuotaAndIconModeKeepsBothPanelRows()
    {
        var reading = Read(Week, Five);
        var panel = QuotaPanel.From(reading, MenuMode.FiveHours, Now);
        Assert.Equal([MenuMode.FiveHours, MenuMode.Weekly, MenuMode.Lowest, MenuMode.Icon], panel.Options);
        Assert.Equal("72%", panel.Title);
        Assert.Contains(panel.Title, panel.Tooltip);
        Assert.Equal("35%", QuotaPanel.From(reading, MenuMode.Weekly, Now).Title);
        Assert.Equal("35%", QuotaPanel.From(reading, MenuMode.Lowest, Now).Title);
        Assert.Equal("0%", QuotaPanel.From(Read(Five with { UsedPercent = 100 }, Week), MenuMode.Lowest, Now).Title);

        var icon = QuotaPanel.From(reading, MenuMode.Icon, Now);
        Assert.Empty(icon.Title);
        Assert.Equal(["72%", "35%"], icon.Rows.Select(row => row.Percent));
        var layout = PanelLayout.Build(icon, reading, false, null, false);
        Assert.Equal(icon.Rows, layout.Parts.OfType<Meter>().Select(meter => meter.Row));
    }

    [Fact]
    public void WeeklyOnlyHidesTheFiveHourChoiceAndFallsBackToTheActualWindow()
    {
        var reading = Read(Week with { UsedPercent = 0 });
        var panel = QuotaPanel.From(reading, MenuMode.FiveHours, Now);
        Assert.Equal("100%", panel.Title);
        Assert.Equal(MenuMode.Weekly, panel.Selected);
        Assert.Single(panel.Rows);
        var settings = PanelLayout.Build(panel, reading, true, null, false);
        var choices = settings.Parts.OfType<Control>().Where(control => control.Checked.HasValue &&
            control.Action != Command.CheckOnLaunch);
        Assert.Equal([Command.Weekly, Command.Icon], choices.Select(control => control.Action));
        Assert.Equal(Command.Weekly, Assert.Single(choices, control => control.Checked == true).Action);
    }

    [Fact]
    public void InitialRefreshHasNoFabricatedQuotaAndKeepsSettingsAndQuitReachable()
    {
        var reading = new Reading();
        var panel = QuotaPanel.From(reading, MenuMode.FiveHours, Now);
        Assert.Equal("--%", panel.Title);
        Assert.Empty(panel.Rows);
        Assert.Empty(panel.Warning);
        var main = PanelLayout.Build(panel, reading, false, null, false);
        Assert.True(Button(main, Command.Settings).Enabled);
        Assert.True(Button(main, Command.Quit).Enabled);
        Assert.False(Button(main, Command.Refresh).Enabled);
        var settings = PanelLayout.Build(panel, reading, true, null, true);
        Assert.True(Button(settings, Command.Settings).Enabled);
        Assert.False(Button(settings, Command.ChooseCli).Enabled);
        Assert.False(Button(settings, Command.Automatic).Enabled);
        Assert.False(Button(settings, Command.Export).Enabled);
    }

    [Fact]
    public void OutageKeepsTheLastReadingWithItsTimestampAndARedactedWarning()
    {
        var previous = Read(Five, Week);
        var reading = previous.Failure(Error(CheckResult.Network));
        var panel = QuotaPanel.From(reading, MenuMode.Weekly, Now);
        Assert.Equal("35% !", panel.Title);
        Assert.Contains(TimeTextFormatter.FormatTime(previous.Snapshot!.FetchedAt.ToLocalTime()), panel.Sync);
        Assert.NotEmpty(panel.Warning);
        Assert.Contains(panel.Warning, panel.Tooltip);
        Assert.Empty(panel.Plan);
        Assert.DoesNotContain(Private, panel.Tooltip + panel.Warning + panel.Sync);
        var main = PanelLayout.Build(panel, reading, false, Private, true);
        Assert.All(main.Parts.OfType<Caption>(), caption => Assert.DoesNotContain(Private, caption.Value));
        Assert.Contains(main.Parts.OfType<Caption>(), caption => caption.Style == LabelStyle.Warning);
        Assert.True(Button(main, Command.Refresh).Enabled);
        var settings = PanelLayout.Build(panel, reading, true, Private, true);
        Assert.True(Button(settings, Command.ChooseCli).Enabled);
        Assert.True(Button(settings, Command.Automatic).Enabled);
        Assert.True(Button(settings, Command.Export).Enabled);
        var report = reading.Report!;
        Assert.Contains(settings.Parts.OfType<Caption>(), caption => caption.Value == $"{report.Stage}.{report.Result}");
    }

    [Fact]
    public void LossOfAccountOrQuotaDropsThePreviousValues()
    {
        foreach (var result in new[] { CheckResult.SignIn, CheckResult.NoGeneralQuota, CheckResult.InvalidReply })
        {
            var reading = Read(Five, Week).Failure(Error(result));
            var panel = QuotaPanel.From(reading, MenuMode.FiveHours, Now);
            Assert.Null(reading.Snapshot);
            Assert.Empty(panel.Rows);
            Assert.Equal("--% !", panel.Title);
            Assert.NotEmpty(panel.Warning);
            Assert.True(Button(PanelLayout.Build(panel, reading, false, null, false), Command.Settings).Enabled);
        }
    }

    [Theory]
    [InlineData(97, 98.2, -1)]
    [InlineData(96, 98.2, -2)]
    [InlineData(52, 50, 2)]
    [InlineData(51, 50, 1)]
    [InlineData(50, 50, 0)]
    [InlineData(0, 1, -1)]
    [InlineData(100, 99, 1)]
    public void NarrowWeeklyGapKeepsTheActualFillAndSignedMargin(double remaining, double pace, int margin)
    {
        var reading = Read(Week with { UsedPercent = 100 - remaining, ResetsAt = Now.AddDays(7 * pace / 100) });
        var panel = QuotaPanel.From(reading, MenuMode.Weekly, Now);
        var layout = PanelLayout.Build(panel, reading, false, null, false);
        var meter = Assert.Single(layout.Parts.OfType<Meter>());
        Assert.Equal((meter.Bounds.Width * remaining / 100, 0d), meter.Widths);
        Assert.Contains(layout.Parts.OfType<Caption>(), c => c.Value == Strings.Format("Usage_WeeklyMargin", margin));
    }

    [Theory]
    [InlineData(3, 9_828, 97.5)]
    [InlineData(33, 6_804, 67.5)]
    public void HalfPointKeepsTheExactRemainingPaceAndSignedMargin(double used, int minutesLeft, double pace)
    {
        var row = QuotaRow.From(Week with { UsedPercent = used, ResetsAt = Now.AddMinutes(minutesLeft) }, Now);
        Assert.Equal(pace, row.Pace);
        Assert.Equal(Strings.Format("Usage_WeeklyMargin", -1), row.Margin);
    }

    [Theory]
    [InlineData(35, 50d, 35, 15)]
    [InlineData(65, 50d, 50, 15)]
    [InlineData(73, null, 73, 0)]
    public void WideWeeklyGapsAndUnreferencedBarsKeepTheirGeometry(
        double remaining, double? pace, double solid, double striped)
    {
        WeeklyUsage? weekly = pace is { } reference ? new(100 - remaining, 100 - reference) : null;
        var meter = new Meter(new Rect(0, 0, 300, 7), new QuotaRow("Quota", remaining, "", weekly));
        Assert.Equal((3 * solid, 3 * striped), meter.Widths);
    }

    [Fact]
    public void StripesRequireTwoIntervalsAtTheRenderedWidth()
    {
        var row = new QuotaRow("Weekly", 55, "", new WeeklyUsage(45, 50));
        var narrow = new Meter(new Rect(0, 0, 158, 7), row);
        var wide = new Meter(new Rect(0, 0, 160, 7), row);
        Assert.Equal((86.9, 0d), narrow.Widths);
        Assert.Equal((80d, 8d), wide.Widths);
    }

    [Fact]
    public void PreciseResetAndWeeklyMarginDisappearWhenTheDeadlineHasPassed()
    {
        var five = QuotaRow.From(Five, Now);
        Assert.Equal(Strings.Format("Usage_ResetsInLessThanMinute",
            TimeTextFormatter.FormatTime(Five.ResetsAt!.Value.ToLocalTime())), five.Reset);
        Assert.Empty(five.Margin);
        var weekly = QuotaRow.From(Week, Now);
        Assert.Equal(50d, weekly.Pace);
        Assert.Equal(Strings.Format("Usage_WeeklyMargin", -15), weekly.Margin);
        Assert.Equal(Strings.Format("Usage_WeeklyMargin", 15),
            QuotaRow.From(Week with { UsedPercent = 35 }, Now).Margin);
        var expired = QuotaRow.From(Week, Week.ResetsAt!.Value.AddSeconds(1));
        Assert.Equal(Strings.Get("Usage_ResetAwaitingUpdate"), expired.Reset);
        Assert.Null(expired.Pace);
        Assert.Empty(expired.Margin);
        var unknown = QuotaRow.From(Week with { ResetsAt = null }, Now);
        Assert.Equal(Strings.Get("Usage_ResetUnavailable"), unknown.Reset);
        Assert.Empty(unknown.Margin);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DynamicLayoutsFitThePanelAndLeaveControlsSeparate(bool settings)
    {
        foreach (var reading in new[] { new Reading(), Read(Week), Read(Five, Week).Failure(Error(CheckResult.TimedOut)) })
        {
            var panel = QuotaPanel.From(reading, MenuMode.Weekly, Now);
            var layout = PanelLayout.Build(panel, reading, settings, null, false);
            Assert.All(layout.Parts, part =>
            {
                var box = part.Bounds;
                Assert.True(box.Width > 0 && box.Height > 0);
                Assert.InRange(box.X, 0, PanelLayout.Width - box.Width);
                Assert.InRange(box.Y, 0, layout.Height - box.Height);
            });
            foreach (var control in layout.Parts.OfType<Control>())
            {
                var a = control.Bounds;
                Assert.DoesNotContain(layout.Parts, part => !ReferenceEquals(part, control) &&
                    part.Bounds.X < a.X + a.Width && a.X < part.Bounds.X + part.Bounds.Width &&
                    part.Bounds.Y < a.Y + a.Height && a.Y < part.Bounds.Y + part.Bounds.Height);
            }
        }
    }
}
