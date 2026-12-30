using System.Globalization;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Diagnostics;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Mac.Views;
using StellaTide.MacCheck;
using static StellaTide.Mac.Tests.PanelLayoutChecks;

namespace StellaTide.Mac.Tests;

public sealed class QuotaPanelTests : IAsyncLifetime, IAsyncDisposable
{
    private readonly MacPanelPlugins _plugins = new(0, _ => { }, _ => Assert.Fail("Unexpected subscription error."));
    public Task InitializeAsync() => Task.CompletedTask;
    public ValueTask DisposeAsync() => _plugins.DisposeAsync();
    Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();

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

    private QuotaPanel Home(Reading reading, MenuMode mode)
    {
        _plugins.Publish(reading);
        return QuotaPanel.From(reading, mode, _plugins.Overview(Now));
    }

    [Theory]
    [InlineData("zh-CN", "插件", "模块", "概览", "返回", "剩余较少的额度")]
    [InlineData("en-US", "Plugins", "MODULES", "OVERVIEW", "Back", "Lowest remaining quota")]
    public void SettingsOnlyListsImplementedModulesAndKeepsMenuChoicesIndependent(
        string language, string title, string group, string module, string back, string lowest)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            var reading = Read(Five, Week);
            var panel = Home(reading, MenuMode.Lowest);
            var settings = PanelLayout.Build(panel, reading, true, null, false);
            var entry = Button(settings, Command.PluginSettings);
            Assert.True(entry.Enabled);
            Assert.Equal(title, entry.Name);

            var layout = PluginSettingsPanel.Build(_plugins.Catalog, handingOff: false);
            CheckBounds(layout);
            Assert.Contains(layout.Parts.OfType<Caption>(), label => label.Value == title);
            Assert.Contains(layout.Parts.OfType<Caption>(), label => label.Value == group);
            Assert.Equal(back, Button(layout, Command.Settings).Name);
            Assert.Collection(layout.Parts.OfType<PluginSwitch>(),
                toggle => Assert.Equal((PluginOption.Overview.Id, module, true, true),
                    (toggle.Id, toggle.Name, toggle.Checked, toggle.Enabled)),
                toggle => Assert.Equal((PluginOption.CreditsAndLimits.Id, language == "zh-CN" ? "额度与限制" : "CREDITS & LIMITS", true, true),
                    (toggle.Id, toggle.Name, toggle.Checked, toggle.Enabled)),
                toggle => Assert.Equal((PluginOption.TokenActivity.Id, language == "zh-CN" ? "TOKEN 活动" : "TOKEN ACTIVITY", true, true),
                    (toggle.Id, toggle.Name, toggle.Checked, toggle.Enabled)),
                toggle => Assert.Equal((PluginOption.UsageAnalysis.Id, language == "zh-CN" ? "用量分析" : "Usage analysis", false, true),
                    (toggle.Id, toggle.Name, toggle.Checked, toggle.Enabled)));
            _plugins.SetEnabled(PluginOption.Overview.Id, false);
            var changed = PluginSettingsPanel.Build(_plugins.Catalog, handingOff: false);
            Assert.True(changed.CanUpdateInPlace(layout));
            Assert.Equal([false, true, true, false], changed.Parts.OfType<PluginSwitch>().Select(toggle => toggle.Checked));
            var locked = PluginSettingsPanel.Build(_plugins.Catalog, handingOff: true);
            Assert.All(locked.Parts.OfType<PluginSwitch>(), toggle => Assert.False(toggle.Enabled));
            Assert.False(locked.CanUpdateInPlace(changed));

            var hidden = Home(reading, MenuMode.Lowest);
            Assert.Null(hidden.Rows);
            Assert.Equal((panel.Title, panel.Tooltip, panel.Selected), (hidden.Title, hidden.Tooltip, hidden.Selected));
            Assert.Equal(panel.Options, hidden.Options);
            var after = PanelLayout.Build(hidden, reading, true, null, false);
            Assert.Equal(language == "zh-CN" ? "通用" : "General", Button(after, Command.GeneralSettings).Name);
            Assert.Contains(after.Parts.OfType<Caption>(), label => label.Value == lowest);
            Assert.Equal(settings.Parts, after.Parts);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MonitoringIsManagedFromSettingsAndSessionsOutsideTheModuleMask(bool enabled)
    {
        var monitor = new MacActivityController(_ => throw new InvalidOperationException("Unexpected setup check"));
        await using var plugins = new MacPanelPlugins(7, _ => Assert.Fail(), _ => Assert.Fail(), monitor);
        var state = new MacActivityState(enabled);
        var reading = Read(Week);
        var settings = PanelLayout.Build(Home(reading, MenuMode.Weekly), reading, true, null, false, activity: state);
        var page = PluginSettingsPanel.Build(plugins.Catalog, false);
        CheckBounds(page);
        Assert.DoesNotContain(page.Parts, part => part is Control { Action: Command.ActivitySettings });
        Assert.DoesNotContain(page.Parts.OfType<Caption>(), c => c.Value == MacText.Localize("Settings_SessionActivity"));
        var entry = Button(settings, Command.ActivitySettings);
        Assert.True(entry.Enabled);
        Assert.Equal(enabled ? MacText.Text("查看状态", "View status") : MacText.Text("设置…", "Set up…"), entry.Name);
        var sessions = PanelLayout.Sessions(_ => null, 600, handingOff: false);
        Assert.True(Button(sessions, Command.ActivitySettings).Enabled);
        Assert.Same(entry, settings.Parts[settings.FocusIndex(Command.ActivitySettings)]);
        Assert.Same(Button(sessions, Command.ActivitySettings), sessions.Parts[sessions.FocusIndex(Command.ActivitySettings)]);
        Assert.Same(monitor, plugins.Catalog.SessionActivity);
        Assert.All(page.Parts.OfType<PluginSwitch>(), option => Assert.False(option.Checked));
        Assert.Equal(4, page.Parts.OfType<PluginSwitch>().Count());
        Assert.Equal(7, plugins.Catalog.Selection.DisabledMask);
    }

    [Fact]
    public async Task PreferencesSurviveRelaunchAndOnlyInstalledModulesAreEditable()
    {
        var saves = new List<PluginSelection>();
        await using (var first = new MacPanelPlugins(22, saves.Add, _ => Assert.Fail()))
        {
            first.SetEnabled(16, true);
            first.SetEnabled(3, false);
            Assert.Empty(saves);
            first.SetEnabled(PluginOption.Overview.Id, false);
            first.SetEnabled(PluginOption.Overview.Id, false);
        }
        var stored = Assert.Single(saves).DisabledMask;
        Assert.Equal(23, stored);
        await using var restored = new MacPanelPlugins(stored, saves.Add, _ => Assert.Fail());
        var initial = new Reading();
        var hidden = QuotaPanel.From(initial, MenuMode.FiveHours, restored.Overview(Now));
        var home = PanelLayout.Build(hidden, initial, false, null, false);
        CheckBounds(home);
        Assert.Null(hidden.Rows);
        Assert.Empty(home.Parts.OfType<Meter>());
        Assert.DoesNotContain(home.Parts.OfType<Caption>(), label => label.Value == MacText.Text(
            "正在读取 Codex 额度…", "Checking Codex quota…"));
        Assert.True(Button(home, Command.Settings).Enabled);
        Assert.True(Button(home, Command.Quit).Enabled);
        Assert.False(Button(home, Command.Refresh).Enabled);
        restored.SetEnabled(PluginOption.Overview.Id, true);
        Assert.Equal(22, saves[^1].DisabledMask);
        Assert.True(restored.Overview(Now) is []);
        restored.SetEnabled(PluginOption.CreditsAndLimits.Id, true);
        Assert.Equal(20, saves[^1].DisabledMask);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(2147483649L)]
    public async Task InvalidDefaultsLeaveOverviewEnabled(long invalid)
    {
        await using var plugins = new MacPanelPlugins(invalid, _ => Assert.Fail(), _ => Assert.Fail());
        Assert.Equal(default, plugins.Catalog.Selection);
        plugins.Publish(Read(Week));
        Assert.True(plugins.Overview(Now) is [{ Percent: "35%" }]);
    }

    [Fact]
    public void ReenablingShowsOnlyCurrentWindowsAndRecomputesTimeWithoutAnotherReading()
    {
        int id = PluginOption.Overview.Id;
        _plugins.Publish(Read(Week));
        Assert.True(_plugins.Overview(Now) is [{ Pace: 50 }]);
        _plugins.SetEnabled(id, false);
        var next = Read(Five);
        _plugins.Publish(next);
        Assert.Null(_plugins.Overview(Now));
        _plugins.SetEnabled(id, true);
        Assert.True(_plugins.Overview(Now) is [{ Percent: "72%" }]);
        var elapsed = _plugins.Overview(Now.AddMinutes(1));
        Assert.NotNull(elapsed);
        Assert.Equal(Strings.Get("Usage_ResetAwaitingUpdate"), Assert.Single(elapsed).Reset);
        _plugins.SetEnabled(id, false);
        var signedOut = next.Failure(Error(CheckResult.SignIn));
        _plugins.Publish(signedOut);
        Assert.Null(_plugins.Overview(Now));
        _plugins.SetEnabled(id, true);
        Assert.True(_plugins.Overview(Now) is []);
    }

    [Fact]
    public void MenuAndFinderSummaryDoNotRequireAnOverviewProjection()
    {
        foreach (var reading in new[] { Read(Five, Week), Read(Week).Failure(Error(CheckResult.SignIn)) })
        foreach (var mode in Enum.GetValues<MenuMode>())
        {
            var shell = QuotaPanel.From(reading, mode);
            var home = Home(reading, mode);
            Assert.Null(shell.Rows);
            Assert.Equal((home.Title, home.Tooltip, home.Sync, home.Warning, home.Selected),
                (shell.Title, shell.Tooltip, shell.Sync, shell.Warning, shell.Selected));
            Assert.Equal(home.Options, shell.Options);
            if (reading.Failed)
            {
                Assert.NotEmpty(shell.Warning);
                Assert.Contains(shell.Warning, shell.Tooltip);
            }
        }
    }

    [Fact]
    public void HiddenOverviewKeepsWarningsRefreshAndBothSessionPages()
    {
        _plugins.SetEnabled(PluginOption.Overview.Id, false);
        var reading = Read(Five, Week).Failure(Error(CheckResult.Network));
        var panel = Home(reading, MenuMode.Weekly);
        Assert.Equal("35% !", panel.Title);
        Assert.Contains(panel.Warning, panel.Tooltip);
        using var sessions = new MacSessionList(() => { });
        sessions.Update(new() { Sessions = Enumerable.Range(1, 7).Select(i =>
            new CodexSessionActivity($"sample-{i}", "turn", CodexTurnStatus.Running)).ToArray() }, Now);
        foreach (var count in new[] { 6, 1 })
        {
            var main = PanelLayout.Build(panel, reading, false, null, false,
                activity: new() { Sessions = sessions.Sessions });
            var list = PanelLayout.Sessions(size => sessions.Page(Now, true, size), 600, false);
            CheckBounds(main);
            CheckBounds(list);
            Assert.Empty(main.Parts.OfType<Meter>());
            Assert.True(Button(main, Command.Sessions).Enabled);
            Assert.Equal(count, list.Parts.OfType<SessionDot>().Count());
            Assert.Contains(main.Parts.OfType<Caption>(), c => c.Style == LabelStyle.Warning && c.Value == panel.Warning);
            Assert.True(Button(main, Command.Refresh).Enabled);
            Assert.Equal(count == 6, Button(list, Command.NextSessions).Enabled);
            sessions.Move(1);
        }
    }

    [Theory]
    [InlineData("pro", "Pro", false)]
    [InlineData("plus", "Plus", true)]
    [InlineData("pro", "Pro", true)]
    [InlineData("  PRO  ", "Pro", true)]
    [InlineData("prolite", "Pro", false)]
    [InlineData("team", "Business", true)]
    [InlineData("ent26", "Enterprise", false)]
    [InlineData("unknown", "", true)]
    [InlineData(null, "", false)]
    public void ReturnedWindowsDecideDisplayRegardlessOfPlan(string? plan, string name, bool both)
    {
        var snapshot = (both ? Read(Five, Week) : Read(Week)).Snapshot!;
        var reading = new Reading(snapshot with { RateLimits = snapshot.RateLimits with { PlanType = plan } },
            Refreshing: false);
        var panel = Home(reading, MenuMode.FiveHours);

        Assert.Equal(name, panel.Plan);
        Assert.Equal(both ? "72%" : "35%", panel.Title);
        Assert.Equal(both, panel.Options.Contains(MenuMode.FiveHours));
        Assert.NotNull(panel.Rows);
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
            var panel = Home(timedOut, MenuMode.Weekly);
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
        var panel = Home(reading, MenuMode.FiveHours);
        Assert.Equal([MenuMode.FiveHours, MenuMode.Weekly, MenuMode.Lowest, MenuMode.Icon], panel.Options);
        Assert.Equal("72%", panel.Title);
        Assert.Contains(panel.Title, panel.Tooltip);
        Assert.Equal("35%", Home(reading, MenuMode.Weekly).Title);
        Assert.Equal("35%", Home(reading, MenuMode.Lowest).Title);
        Assert.Equal("0%", Home(Read(Five with { UsedPercent = 100 }, Week), MenuMode.Lowest).Title);

        var icon = Home(reading, MenuMode.Icon);
        Assert.Empty(icon.Title);
        Assert.NotNull(icon.Rows);
        Assert.Equal(["72%", "35%"], icon.Rows.Select(row => row.Percent));
        var layout = PanelLayout.Build(icon, reading, false, null, false);
        Assert.Equal(icon.Rows, layout.Parts.OfType<Meter>().Select(meter => meter.Row));
    }

    [Fact]
    public void WeeklyOnlyHidesTheFiveHourChoiceAndFallsBackToTheActualWindow()
    {
        var reading = Read(Week with { UsedPercent = 0 });
        var saved = MacGeneralPreferences.Load(key => key == "MenuDisplayMode" ? (int)MenuMode.FiveHours : 0);
        var panel = Home(reading, saved.Mode);
        Assert.Equal("100%", panel.Title);
        Assert.Equal(MenuMode.Weekly, panel.Selected);
        Assert.NotNull(panel.Rows);
        Assert.Single(panel.Rows);
        var settings = GeneralSettingsPanel.Build(panel, saved, new(), false);
        var picker = Assert.Single(settings.Parts.OfType<GeneralPicker>(), x => x.Option == GeneralOption.Quota);
        Assert.Equal([MenuMode.Weekly], picker.Choices.Select(choice => (MenuMode)choice.Value));
        Assert.True(Button(settings, Command.ToggleIconOnly).Enabled);
        Assert.Equal((int)MenuMode.Weekly, picker.Selected);

        var restored = Home(Read(Week, Five), saved.Mode);
        Assert.Equal(MenuMode.FiveHours, restored.Selected);
        Assert.Equal("72%", restored.Title);
    }

    [Theory]
    [InlineData("zh-CN", 1440, "1 天限制")]
    [InlineData("en-US", 43200, "30d limit")]
    [InlineData("zh-CN", 10000, "10000 分钟限制")]
    public void UnnamedPeriodKeepsItsDurationInTheMenuAndFallback(string language, long minutes, string label)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            var reading = Read(Week with { WindowDurationMinutes = minutes });
            var panel = Home(reading, MenuMode.Weekly);
            Assert.Equal([MenuMode.Lowest, MenuMode.Icon], panel.Options);
            Assert.Equal(MenuMode.Lowest, panel.Selected);
            Assert.Contains(label, panel.Tooltip);
            var row = Assert.Single(panel.Rows!);
            Assert.Equal(label, row.Name);
            Assert.Null(row.Mode);
            Assert.Null(row.Pace);
            var source = new SourcePanelState(SourcePreferences.Legacy, new(), QuotaSource.Codex,
                CodexMode: MenuMode.Weekly);
            Assert.Contains(label, source.Footer(panel));
            Assert.Empty(Home(reading, MenuMode.Lowest).Fallback);
            var restored = Home(Read(Week, Five), MenuMode.Weekly);
            Assert.Equal(MenuMode.Weekly, restored.Selected);
            Assert.Empty(restored.Fallback);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Fact]
    public void InitialRefreshHasNoFabricatedQuotaAndKeepsSettingsAndQuitReachable()
    {
        var reading = new Reading();
        var panel = Home(reading, MenuMode.FiveHours);
        Assert.Equal("--%", panel.Title);
        Assert.NotNull(panel.Rows);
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
    public void PartialQuotaIsFreshForDisplayAndANetworkFailureTakesPrecedence()
    {
        var initial = Read(Week);
        var snapshot = initial.Snapshot!;
        var partial = snapshot with { RateLimits = snapshot.RateLimits with { HasMalformedWindows = true } };
        var reading = initial.Success(partial, Error(CheckResult.InvalidReply));
        var panel = Home(reading, MenuMode.FiveHours);
        Assert.Equal("35%", panel.Title);
        Assert.NotEmpty(panel.Warning);
        var credits = new CreditDetails(new(true, false, "24"), null, null, []);
        var page = PanelLayout.Build(panel, reading, false, null, false, credits: credits);
        Assert.Contains(page.Parts.OfType<Caption>(), label => label.Style == LabelStyle.Warning && label.Value == panel.Warning);
        Assert.Contains("24", Assert.Single(page.Parts.OfType<CreditLink>()).Value);
        var stale = Home(reading.Failure(Error(CheckResult.Network)), MenuMode.FiveHours);
        Assert.Equal(QuotaPanel.Problem(CheckResult.Network), stale.Warning);
        Assert.Equal("35% !", stale.Title);
    }

    [Fact]
    public void OutageKeepsTheLastReadingWithItsTimestampAndARedactedWarning()
    {
        var previous = Read(Five, Week);
        var reading = previous.Failure(Error(CheckResult.Network));
        var panel = Home(reading, MenuMode.Weekly);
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
            var panel = Home(reading, MenuMode.FiveHours);
            Assert.Null(reading.Snapshot);
            Assert.NotNull(panel.Rows);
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
        var panel = Home(reading, MenuMode.Weekly);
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
            var panel = Home(reading, MenuMode.Weekly);
            var layout = PanelLayout.Build(panel, reading, settings, null, false);
            CheckBounds(layout);
        }
    }
}
