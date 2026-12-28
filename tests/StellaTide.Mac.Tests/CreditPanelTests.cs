using System.Globalization;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Diagnostics;
using StellaTide.Domain;
using StellaTide.Mac.Views;
using StellaTide.MacCheck;
using StellaTide.Views.ViewModels;
using static StellaTide.Mac.Tests.PanelLayoutChecks;

namespace StellaTide.Mac.Tests;

public sealed class CreditPanelTests
{
    // Choose the local calendar day explicitly, so the same cases run on both CI hosts.
    private static readonly DateTimeOffset Now = new(new DateTime(2030, 12, 30, 10, 0, 0, DateTimeKind.Local));
    private static readonly QuotaPanel Quota = new("80%", "", "Pro", "Sync", "",
        [new("5-hour", 80, "Reset", null), new("Weekly", 50, "Reset", new(50, 40))], MenuMode.FiveHours, []);
    private static readonly ModelLimit Five = new("Example", new("5h limit", 65, 300, Now.AddHours(2)));
    private static readonly ModelLimit Weekly = new("Example", new("Weekly limit", 29, 10_080, null));
    private static readonly CreditDetails Full = new(new(true, false, "120"), new("15", "50", 70, Now.AddDays(2)),
        new(2, [Now.AddDays(1), Now.AddDays(2)]), [Five, Weekly]);

    private static CreditLink Link(CreditDetails details, DateTimeOffset? now = null) =>
        CreditPanel.Link(new(18, 0, 316, 32), details, now ?? Now, false, true);

    private static string[] Labels(PanelLayout layout) => layout.Parts.OfType<Caption>().Select(c => c.Value).ToArray();

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void SingleLineOpensOnlyReturnedFieldsInTheCurrentLanguage(string language)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            bool zh = language == "zh-CN";
            var link = Link(Full);
            Assert.Equal(zh ? "额度与限制" : "Credits & Limits", link.Title);
            Assert.Equal(zh ? "可重置 2 次 · 最早明天到期" : "2 resets · first expires tomorrow", link.Value);
            Assert.Equal(zh ? "可重置 2 次" : "2 resets", link.ShortValue);
            var page = CreditPanel.Build(Full, Quota, Now);
            CheckBounds(page);
            var labels = Labels(page);
            Assert.Contains(link.Title, labels);
            Assert.Contains(zh ? "剩余 120" : "120 remaining", labels);
            Assert.Contains(zh ? "已用 15 / 50 · 剩余 70%" : "15 of 50 · 70% remaining", labels);
            Assert.Contains(zh ? "可用重置 · 2 次" : "Available resets · 2", labels);
            Assert.Contains(zh ? "第 1 张到期时间" : "Reset 1 expires", labels);
            Assert.Contains(zh ? "第 2 张到期时间" : "Reset 2 expires", labels);
            Assert.Contains(labels, text => text.StartsWith(zh ? "2031年1月1日 " : "Jan 1, 2031 ", StringComparison.Ordinal));
            Assert.Contains(zh ? "Example · 5 小时" : "Example · 5-hour", labels);
            Assert.Contains(zh ? "Example · 每周" : "Example · Weekly", labels);
            Assert.Contains(zh ? "暂无重置时间" : "Reset time unavailable", labels);
            Assert.Equal([Command.Refresh, Command.CreditsBack], page.Parts.OfType<Control>().Select(c => c.Action));
            var meters = page.Parts.OfType<Meter>().ToArray();
            Assert.Equal(["35%", "71%"], meters.Select(m => m.Row.Percent));
            Assert.All(meters, m => Assert.Equal(0, m.Widths.Striped));
            var refreshing = CreditPanel.Build(Full, Quota, Now, refreshing: true);
            Assert.True(refreshing.CanUpdateInPlace(page));
            Assert.False(Button(refreshing, Command.Refresh).Enabled);
            Assert.True(Button(refreshing, Command.CreditsBack).Enabled);

            var noReset = Full with { Resets = null };
            Assert.Contains("120", Link(noReset).Value);
            Assert.Contains("70%", Link(noReset with { Balance = null }).Value);
            var onlyModels = noReset with { Balance = null, Spending = null };
            Assert.Equal(zh ? "2 项模型限制" : "2 model limits", Link(onlyModels).Value);
            Assert.DoesNotContain(zh ? "账号" : "Account", Labels(CreditPanel.Build(onlyModels, Quota, Now)));
            Assert.Equal(zh ? "1 项模型限制" : "1 model limit", Link(onlyModels with { Models = [Five] }).Value);
            var zero = Full with { Resets = new(0, []) };
            Assert.Contains("120", Link(zero).Value);
            Assert.Contains(zh ? "可用重置 · 0 次" : "Available resets · 0", Labels(CreditPanel.Build(zero, Quota, Now)));
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Fact]
    public void BalanceAndSpendUseTheReturnedUnitsAndPercentageEvenWithAZeroLimit()
    {
        foreach (var (balance, key) in new (CreditBalance, string)[]
        {
            (new(true, true, null), "Common_Unlimited"),
            (new(true, false, null), "Common_Available"),
            (new(false, false, null), "Common_NoneAvailable")
        })
        {
            var details = new CreditDetails(balance, null, null, []);
            Assert.Contains(MacText.Localize(key), Link(details).Value);
            Assert.Contains(MacText.Localize(key), Labels(CreditPanel.Build(details, Quota, Now)));
        }
        var spend = new CreditDetails(new(true, false, "1.20 USD"), new("0", "0", 37, Now), null, []);
        var page = CreditPanel.Build(spend, Quota, Now);
        CheckBounds(page);
        Assert.Contains("1.20 USD", Link(spend).Value);
        Assert.Contains(Labels(page), text => text.Contains("37%", StringComparison.Ordinal));
        Assert.Contains(MacText.Text("等待刷新", "Awaiting refresh"), Labels(page));
        Assert.Empty(page.Parts.OfType<Meter>());
    }

    [Fact]
    public void DatesUseLocalCalendarDaysAndDisappearAtTheFirstExpiry()
    {
        var soon = Now.AddMinutes(20).ToUniversalTime();
        var sameDay = new CreditDetails(null, null, new(1, [soon]), []);
        var link = Link(sameDay, Now.ToOffset(TimeSpan.FromHours(-10)));
        Assert.Contains(MacText.Text("今天", "today"), link.Value);
        Assert.Contains(TimeTextFormatter.FormatTime(soon.ToLocalTime()), link.Value);
        Assert.DoesNotContain(MacText.Text("最早", "first"), link.Value);
        Assert.Contains(MacText.Text("1月1日", "Jan 1"), Link(sameDay with { Resets = new(1, [Now.AddDays(2)]) }).Value);
        var partial = sameDay with { Resets = new(2, [soon]) };
        Assert.Equal(Link(partial).ShortValue, Link(partial).Value);
        var pending = MacText.Text("等待刷新", "Awaiting refresh");
        foreach (var details in new[] { sameDay, partial, Full with { Resets = new(2, [soon, Now.AddDays(1)]) } })
        {
            Assert.NotEqual(pending, Link(details, soon.AddTicks(-1)).Value);
            Assert.Equal(pending, Link(details, soon).Value);
            var page = CreditPanel.Build(details, Quota, soon);
            CheckBounds(page);
            Assert.Contains(Labels(page), text => text.EndsWith(pending, StringComparison.Ordinal));
            Assert.DoesNotContain(Labels(page), text => text.Contains(MacText.Text("第 1 张", "Reset 1"), StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(long.MaxValue)]
    public void CountOnlyShowsAtMostOneExpiryHintAndNeverAllocatesPerCard(long count)
    {
        var details = new CreditDetails(null, null, new(count, []), []);
        var home = Link(details);
        Assert.Equal(home.ShortValue, home.Value);
        Assert.Contains(count.ToString(CultureInfo.CurrentCulture), home.Value);
        var page = CreditPanel.Build(details, Quota, Now);
        CheckBounds(page);
        Assert.Equal(count == 0 ? 0 : 1, Labels(page).Count(s => s == MacText.Text("未提供到期时间", "Expiry not provided")));
        Assert.Equal([Command.Refresh, Command.CreditsBack], page.Parts.OfType<Control>().Select(c => c.Action));
    }

    [Fact]
    public void PermanentResetsDoNotHideOrInventAnExpiryDate()
    {
        var permanent = new CreditDetails(null, null, new(2, [], NonExpiring: 2), []);
        Assert.Equal(Link(permanent).ShortValue, Link(permanent).Value);
        var page = CreditPanel.Build(permanent, Quota, Now);
        Assert.Contains(MacText.Text("2 次长期有效", "2 resets never expire"), Labels(page));
        var mixed = permanent with { Resets = new(3, [Now.AddDays(1)], NonExpiring: 2) };
        Assert.Contains(MacText.Text("明天", "tomorrow"), Link(mixed).Value);
        var partial = permanent with { Resets = new(5, [Now.AddDays(1)], NonExpiring: 2) };
        Assert.Equal(Link(partial).ShortValue, Link(partial).Value);
        var pages = new CreditPages();
        pages.Move(Command.NextCredits);
        var last = CreditPanel.Build(partial, Quota, Now, pages);
        CheckBounds(last);
        Assert.Contains(MacText.Text("另有 2 次未提供到期时间", "2 more · Expiry not provided"), Labels(last));
    }

    [Fact]
    public void PagesMoveIndependentlyAndClampOnRefreshAndAccountChanges()
    {
        var details = Full with
        {
            Resets = new(5, [Now.AddHours(1), Now.AddHours(2)]),
            Models = [Five, Weekly, new("", new("Primary limit", 100, null, Now))]
        };
        var selection = new CreditPages();
        var scope = new object();
        selection.SelectAccount(scope);
        var first = CreditPanel.Build(details, Quota, Now, selection);
        CheckBounds(first);
        Assert.False(Button(first, Command.PreviousCredits).Enabled);
        Assert.False(Button(first, Command.PreviousModels).Enabled);
        Assert.True(Button(first, Command.NextCredits).Enabled);
        Assert.True(Button(first, Command.NextModels).Enabled);
        selection.Move(Command.NextCredits);
        var second = CreditPanel.Build(details, Quota, Now, selection);
        Assert.Equal(first.Height, second.Height);
        Assert.Contains(MacText.Text("另有 3 次未提供到期时间", "3 more · Expiry not provided"), Labels(second));
        Assert.True(Button(second, Command.PreviousCredits).Enabled);
        Assert.False(Button(second, Command.NextCredits).Enabled);
        Assert.Equal(first.Parts.OfType<Meter>(), second.Parts.OfType<Meter>());
        selection.Move(Command.NextModels);
        selection.SelectAccount(scope);
        var last = CreditPanel.Build(details, Quota, Now, selection);
        CheckBounds(last);
        Assert.Equal(first.Height, last.Height);
        var row = Assert.Single(last.Parts.OfType<Meter>()).Row;
        Assert.StartsWith(MacText.Text("模型 · ", "Model · "), row.Name);
        Assert.Equal("0%", row.Percent);
        Assert.Equal(MacText.Localize("Usage_ResetAwaitingUpdate"), row.Reset);
        Assert.True(Button(last, Command.PreviousModels).Enabled);
        Assert.False(Button(last, Command.NextModels).Enabled);
        Assert.All(CreditPanel.Build(details, Quota, Now, selection, handingOff: true).Parts.OfType<Control>(),
            button => Assert.False(button.Enabled));
        Assert.Equal((1, 1), (selection.Resets, selection.Models));
        CreditPanel.Build(details with { Resets = null }, Quota, Now, selection);
        Assert.Equal((0, 1), (selection.Resets, selection.Models));
        selection.Move(Command.NextCredits);
        selection.SelectAccount(new object());
        Assert.Equal((0, 0), (selection.Resets, selection.Models));
        selection.Move(Command.PreviousCredits);
        selection.Move(Command.PreviousModels);
        CreditPanel.Build(details, Quota, Now, selection);
        Assert.Equal((0, 0), (selection.Resets, selection.Models));
    }

    [Theory]
    [InlineData(nameof(CheckResult.Network))]
    [InlineData(nameof(CheckResult.Disconnected))]
    [InlineData(nameof(CheckResult.TimedOut))]
    [InlineData(nameof(CheckResult.Throttled))]
    public async Task FailureHidesResetsEvenWhenTheSameSnapshotIsReplayed(string category)
    {
        var error = Enum.Parse<CheckResult>(category);
        await using var plugins = new MacPanelPlugins(0, _ => { }, _ => Assert.Fail());
        var report = CheckReport.For(new(CliSource.Path, null, false, false), Program.VersionNumber) with { Result = error };
        foreach (var details in new[] { Full, new CreditDetails(null, null, Full.Resets, []) })
        {
            var snapshot = Snapshot(details);
            var success = new Reading().Success(snapshot, null);
            plugins.Publish(success);
            Assert.Same(details, plugins.Credits);
            var failed = success.Failure(report);
            Assert.Same(snapshot, failed.Snapshot);
            plugins.Publish(failed);
            plugins.SetEnabled(PluginOption.CreditsAndLimits.Id, false);
            plugins.SetEnabled(PluginOption.CreditsAndLimits.Id, true);
            Assert.Null(plugins.Credits?.Resets);
            var panel = QuotaPanel.From(failed, MenuMode.Lowest);
            var layout = PanelLayout.Build(panel, failed, false, null, false, credits: plugins.Credits);
            if (details.Balance == null)
            {
                Assert.Null(plugins.Credits);
                Assert.Empty(layout.Parts.OfType<CreditLink>());
            }
            else
            {
                Assert.Equal(MacText.Text("上次读数", "Last reading"), Assert.Single(layout.Parts.OfType<CreditLink>()).Value);
                var page = CreditPanel.Build(plugins.Credits!, panel, Now);
                CheckBounds(page);
                Assert.Contains(panel.Warning, Labels(page));
                Assert.Contains(panel.Sync, Labels(page));
                Assert.DoesNotContain(Labels(page), text => text.StartsWith(MacText.Text("可用重置", "Available resets"), StringComparison.Ordinal));
            }
            plugins.Publish(failed.Success(snapshot, null));
            Assert.Same(details, plugins.Credits);
            plugins.Publish(new Reading());
            Assert.Null(plugins.Credits);
        }
    }

    private static UsageSnapshot Snapshot(CreditDetails? details, string? account = "account")
    {
        var general = new UsageLimitBucket("codex", "Codex", true, [Five.Window, Weekly.Window], null, null, null, null);
        return new UsageSnapshot(new([general], "pro", null) { AccountKey = account }, Now) { ReadOnlyDetails = details };
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void AllModuleCombinationsKeepTheSessionEntrySeparateFromCreditsAndTokens(string language)
    {
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            var chart = TokenHistory.From(null, DateOnly.FromDateTime(Now.DateTime));
            var analysis = UsageAnalysisPanelTests.Sample(UsageAnalysisRange.Today);
            var selection = new TokenSelection();
            var reading = new Reading().Success(Snapshot(Full), null);
            foreach (int mask in Enumerable.Range(0, 16))
            foreach (bool warning in new[] { false, true })
            foreach (bool both in new[] { false, true })
            foreach (int total in new[] { 0, 1, 14 })
            {
                var enabled = new PluginSelection(mask);
                bool showOverview = enabled.IsEnabled(PluginOption.Overview.Id);
                bool showCredits = enabled.IsEnabled(PluginOption.CreditsAndLimits.Id);
                bool showTokens = enabled.IsEnabled(PluginOption.TokenActivity.Id);
                bool showAnalysis = enabled.IsEnabled(PluginOption.UsageAnalysis.Id);
                var quota = Quota with
                {
                    Rows = !showOverview ? null : both ? Quota.Rows : [Quota.Rows![1]],
                    Warning = warning ? "Network" : ""
                };
                var activity = new MacActivityState
                {
                    Sessions = Enumerable.Range(0, total).Select(i =>
                        new CodexSessionActivity($"session-{i}", "turn", CodexTurnStatus.WaitingForAnswer)).ToArray()
                };
                var page = PanelLayout.Build(quota, reading, false, null, false, activity: activity,
                    tokens: showTokens ? (chart, selection) : null,
                    credits: showCredits ? Full : null, now: Now, analysis: showAnalysis ? analysis : null);
                if (showAnalysis) CheckDocumentBounds(page);
                else CheckBounds(page);
                Assert.Equal(showOverview ? both ? 2 : 1 : 0, page.Parts.OfType<Meter>().Count());
                Assert.Equal(showCredits ? 1 : 0, page.Parts.OfType<CreditLink>().Count());
                Assert.Equal(showTokens ? 1 : 0, page.Parts.OfType<TokenPanel>().Count());
                Assert.Equal(showAnalysis ? 1 : 0, page.Parts.OfType<AnalysisRangePicker>().Count());
                Assert.Empty(page.Parts.OfType<SessionDot>());
                var entry = page.Parts.OfType<Control>().SingleOrDefault(item => item.Action == Command.Sessions);
                Assert.Equal(total, entry?.SessionStates?.Length ?? 0);
                if (total == 14 && mask == 0)
                {
                    var link = page.Parts.OfType<CreditLink>().Single();
                    Assert.True(page.Parts.OfType<Meter>().Last().Bounds.Y < link.Bounds.Y);
                    Assert.True(link.Bounds.Y < page.Parts.OfType<TokenPanel>().Single().Bounds.Y);
                    Assert.True(entry!.Bounds.Y < link.Bounds.Y);
                }
            }
        }
        finally { CultureInfo.CurrentUICulture = before; }
    }

    [Fact]
    public void AShortScreenUsesAnAccessibleCreditIconAndKeepsTheSessionEntry()
    {
        var reading = new Reading().Success(Snapshot(Full), null);
        var activity = new MacActivityState { Sessions = [new("request", "turn", CodexTurnStatus.WaitingForApproval)] };
        var chart = TokenHistory.From(null, DateOnly.FromDateTime(Now.DateTime));
        var selection = new TokenSelection();
        PanelLayout Page(int budget, CreditDetails? details, bool busy = false) =>
            PanelLayout.Build(Quota, reading with { Refreshing = busy }, false, null, false, activity: activity,
                tokens: (chart, selection),
                credits: details, now: Now, availableHeight: budget);
        var normal = Page(600, Full);
        int budget = normal.Height - 1;
        var compact = Page(budget, Full);
        CheckBounds(compact);
        Assert.Single(normal.Parts.OfType<CreditLink>());
        Assert.Empty(compact.Parts.OfType<CreditLink>());
        Assert.Equal(CodexTurnStatus.WaitingForApproval, Assert.Single(Button(compact, Command.Sessions).SessionStates!));
        var icon = Button(compact, Command.Credits);
        Assert.Contains(Link(Full).Value, icon.Name);
        Assert.Equal("creditcard", icon.Symbol);
        Assert.Equal(36, normal.Height - compact.Height);
        Assert.True(Page(budget, Full with { Resets = null }).CanUpdateInPlace(compact));
        Assert.Equal(icon, compact.Parts[compact.FocusIndex(Command.Credits)]);
        var absent = Page(budget, null);
        Assert.Equal(Button(absent, Command.Refresh), absent.Parts[absent.FocusIndex(Command.Credits)]);
        var busy = Page(budget, null, busy: true);
        Assert.Equal(Button(busy, Command.Settings), busy.Parts[busy.FocusIndex(Command.Credits)]);
    }

    [Fact]
    public void DetailKeyboardNavigationStaysWithinTheListAndReturnsToBackAfterItShrinks()
    {
        var multiple = Full with
        {
            Models = [Five, Weekly, Five],
            Resets = new(3, [Now.AddHours(1), Now.AddHours(2), Now.AddHours(3)])
        };
        var pages = new CreditPages();
        foreach (var (next, previous) in new[] { (Command.NextCredits, Command.PreviousCredits),
            (Command.NextModels, Command.PreviousModels) })
        {
            var start = CreditPanel.Build(multiple, Quota, Now, pages);
            Assert.Equal(Button(start, next), start.Parts[start.FocusIndex(previous)]);
            pages.Move(next);
            var end = CreditPanel.Build(multiple, Quota, Now, pages);
            Assert.Equal(Button(end, previous), end.Parts[end.FocusIndex(next)]);
            var single = CreditPanel.Build(Full, Quota, Now, pages);
            Assert.Equal(Button(single, Command.CreditsBack), single.Parts[single.FocusIndex(next)]);
        }
    }

    [Fact]
    public void LongModelPeriodsKeepTheirDurationAndDoNotInheritWeeklyPace()
    {
        var details = Full with
        {
            Models = [new(new string('W', 96), new("Weekly limit", 0, 43_200, null)),
                new("Example", new("Weekly limit", 100, 11_111, null))]
        };
        var page = CreditPanel.Build(details, Quota, Now);
        CheckBounds(page);
        var names = page.Parts.OfType<Meter>().Select(row => row.Row.Name).ToArray();
        Assert.EndsWith(MacText.Text("30 天", "30-day"), names[0]);
        Assert.EndsWith(MacText.Text("11111 分钟", "11111-minute"), names[1]);
    }

    [Fact]
    public async Task TheCurrentResponseAloneControlsDisplayAndMenuTextIsUnchanged()
    {
        await using var plugins = new MacPanelPlugins(0, _ => { }, _ => Assert.Fail());
        var first = new Reading().Success(Snapshot(Full), null);
        plugins.Publish(first);
        Assert.Same(Full, plugins.Credits);
        var plain = first.Success(Snapshot(null), null);
        foreach (var mode in Enum.GetValues<MenuMode>())
        {
            var menu = QuotaPanel.From(first, mode);
            var original = QuotaPanel.From(plain, mode);
            Assert.Equal((original.Title, original.Tooltip), (menu.Title, menu.Tooltip));
        }
        plugins.SetEnabled(PluginOption.Overview.Id, false);
        Assert.Same(Full, plugins.Credits);
        plugins.SetEnabled(PluginOption.CreditsAndLimits.Id, false);
        var next = first.Success(Snapshot(null, "new"), null);
        plugins.Publish(next);
        plugins.SetEnabled(PluginOption.CreditsAndLimits.Id, true);
        Assert.Null(plugins.Credits);
        var anonymous = next.Success(Snapshot(Full, null), null);
        plugins.Publish(anonymous);
        Assert.Same(Full, plugins.Credits);
        var other = anonymous.Success(Snapshot(Full with { Resets = null }, null), null);
        Assert.NotSame(anonymous.AccountScope, other.AccountScope);
        plugins.Publish(other);
        Assert.Null(plugins.Credits!.Resets);
        var network = CheckReport.For(new(CliSource.Path, null, false, false), Program.VersionNumber)
            with { Result = CheckResult.Network };
        plugins.Publish(other.Failure(network));
        Assert.Null(plugins.Credits);
        plugins.Publish(other.Failure(null));
        Assert.Null(plugins.Credits);
    }
}
