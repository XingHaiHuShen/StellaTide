using System.Globalization;
using StellaTide.Application;
using StellaTide.Application.Updates;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Mac.Views;

namespace StellaTide.Mac.Tests;

[CollectionDefinition(nameof(MacLocalizationTests), DisableParallelization = true)]
public sealed class MacLocalizationIsolation;

internal sealed class RestoreMacCulture : IDisposable
{
    private readonly CultureInfo _original = Strings.Current.Culture;
    private readonly CultureInfo _region = Strings.Current.WindowsRegionalCulture;
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
    private readonly CultureInfo _ui = CultureInfo.CurrentUICulture;
    private readonly CultureInfo? _defaultCulture = CultureInfo.DefaultThreadCurrentCulture;
    private readonly CultureInfo? _defaultUi = CultureInfo.DefaultThreadCurrentUICulture;

    public void Dispose()
    {
        Strings.Current.SetCulture(_original, _region);
        CultureInfo.CurrentCulture = _culture;
        CultureInfo.CurrentUICulture = _ui;
        CultureInfo.DefaultThreadCurrentCulture = _defaultCulture;
        CultureInfo.DefaultThreadCurrentUICulture = _defaultUi;
    }
}

[Collection(nameof(MacLocalizationTests))]
public sealed class MacLocalizationTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(new DateTime(2030, 1, 5, 21, 34, 47, DateTimeKind.Local));
    private readonly RestoreMacCulture _restore = new();
    public void Dispose() => _restore.Dispose();

    [Fact]
    public void ChineseLookupsWorkWithoutAnExactSatelliteAndSwitchBackToEnglish()
    {
        var english = CultureInfo.GetCultureInfo("en-US");
        foreach (var name in new[] { "zh", "zh-Hans", "zh-Hans-CN", "zh-CN" })
        {
            var chinese = CultureInfo.GetCultureInfo(name);
            MacLocalization.Apply(chinese, CultureInfo.InvariantCulture);
            Assert.Equal("选择数据来源", SourceSettingsPanel.Choose);
            Assert.Equal("取消", ResetPrompt.Cancel);
            Assert.Equal("累计 Token", Strings.Get("Token_Lifetime"));
            Assert.Equal("剩余 12", Strings.FormatForCulture(chinese, "Usage_CreditsRemaining", 12));
            Assert.Equal("Lifetime tokens", Strings.GetForCulture("Token_Lifetime", english));
            Assert.Equal("MissingKey", Strings.Get("MissingKey"));
            var reset = new DateTimeOffset(new DateTime(2030, 1, 5, 21, 34, 0, DateTimeKind.Local));
            var row = QuotaRow.From(new("Weekly limit", 50, 10_080, reset), reset.AddDays(-3.5));
            Assert.Equal("每周额度", row.Name);
            Assert.Equal("余量 0%", row.Margin);
            Assert.EndsWith("21:34 重置", row.Reset, StringComparison.Ordinal);
            var activity = TokenHistory.From(new(123, 12, 82_080, 0, 4, []), new(2030, 1, 5));
            Assert.Equal(("最长任务时长", "22 小时 48 分钟"), activity.Metrics[2]);
            Assert.Equal(("当前连续天数", "0 天"), activity.Metrics[3]);

            MacLocalization.Apply(english, CultureInfo.InvariantCulture);
            Assert.Equal("Choose data sources", SourceSettingsPanel.Choose);
            Assert.Equal("Cancel", ResetPrompt.Cancel);
            Assert.Equal("Lifetime tokens", Strings.Get("Token_Lifetime"));
            Assert.Equal("累计 Token", Strings.GetForCulture("Token_Lifetime", chinese));
            Assert.Equal("Settings", Strings.GetForCulture("Common_Settings", CultureInfo.GetCultureInfo("fr-FR")));
        }
    }

    [Theory]
    [InlineData("en-US", TimeFormatPreference.TwelveHour, "9:34 PM", "9:34:47 PM")]
    [InlineData("zh-CN", TimeFormatPreference.TwelveHour, "下午 9:34", "下午 9:34:47")]
    [InlineData("en-US", TimeFormatPreference.TwentyFourHour, "21:34", "21:34:47")]
    [InlineData("zh-CN", TimeFormatPreference.Automatic, "21.34", "21.34.47")]
    public async Task TimePreferenceReachesQuotaCreditsConfirmationAndAutoReset(
        string language, TimeFormatPreference format, string time, string seconds)
    {
        var regional = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        regional.DateTimeFormat.ShortTimePattern = "HH.mm";
        regional.DateTimeFormat.LongTimePattern = "HH.mm.ss";
        MacLocalization.Apply(CultureInfo.GetCultureInfo(language), regional);
        var state = MacResetPanelTests.Ready(Now);
        var reading = new Reading().Success(state.Source!, null);
        await using var plugins = new MacPanelPlugins(0, _ => Assert.Fail(), _ => Assert.Fail());
        plugins.Publish(reading);
        var quota = QuotaPanel.From(reading, MenuMode.Weekly, plugins.Overview(Now, format), format);
        Assert.Contains(time, quota.Sync);
        Assert.Contains(time, Assert.Single(quota.Rows!).Reset);
        Assert.Contains(time, QuotaRow.From(new("5-hour limit", 50, 300, Now), Now.AddHours(-1), format).Reset);

        var today = new CreditDetails(null, null, new(1, [Now]), []);
        var home = PanelLayout.Build(quota, reading, false, null, false, credits: today, now: Now.AddHours(-1));
        var link = Assert.Single(home.Parts.OfType<CreditLink>());
        Assert.Contains(time, link.Value);
        Assert.Contains(time, link.CompactDate);

        var details = plugins.Credits!;
        var readOnly = CreditPanel.Build(details, quota, Now);
        var usable = CreditPanel.Build(details, quota, Now, state: state);
        foreach (var page in new[] { readOnly, usable })
        {
            var labels = page.Parts.OfType<Caption>().Select(c => c.Value).ToArray();
            // One spend limit, two resets, two models and the last successful sync.
            Assert.Equal(6, labels.Count(value => value.Contains(time, StringComparison.Ordinal)));
        }
        var use = usable.Parts.OfType<Control>().First(button => button.Action == Command.UseReset);
        Assert.Contains(time, use.AccessibleName);
        Assert.Contains(time, ResetText.Manual(use.ResetChoice!, Now, format).Explanation);
        var scheduled = state with { Automatic = new(true, true, Now.AddDays(1), false, null) };
        var settings = PluginSettingsPanel.Usage(scheduled, false, format);
        Assert.Contains(settings.Parts.OfType<Caption>(), c => c.Value.EndsWith(seconds, StringComparison.Ordinal));
        foreach (var update in new[]
        {
            new UpdateState(UpdateStage.RateLimited) { RetryAt = Now },
            new UpdateState { ChannelProblem = new(UpdateQueryFailure.RateLimited, Now) }
        })
        {
            var page = PanelLayout.Build(quota, reading, true, null, false, update);
            Assert.Contains(page.Parts.OfType<Caption>(), c => c.Value.Contains(seconds, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task LanguageChangeRebuildsTokenLabelsAndControlsWithoutRestartingTheSource()
    {
        MacLocalization.Apply(CultureInfo.GetCultureInfo("en-US"), CultureInfo.InvariantCulture);
        var runs = new List<TokenPanelTests.Source>();
        await using var plugins = new MacPanelPlugins(0, _ => Assert.Fail(), _ => Assert.Fail());
        var reading = new Reading().Success(MacResetPanelTests.Ready(Now).Source!, null);
        plugins.Publish(reading);
        plugins.StartTokens((_, allow) => { runs.Add(new(allow)); return runs[^1]; }, () => { });
        var source = Assert.Single(runs);
        source.Push(new(123, 12, 82_080, 0, 4, [new(DateOnly.FromDateTime(Now.DateTime), 12)]));
        plugins.Publish(reading);
        PanelLayout Home() => PanelLayout.Build(QuotaPanel.From(reading, MenuMode.Weekly),
            reading, false, null, false, tokens: plugins.Tokens(Now));
        var english = Home();
        var (history, selection) = plugins.Tokens(Now)!.Value;
        selection.Select(history, 11);
        selection.Summary = true;
        Assert.Equal("Today", history.Days[^1].DateLabel);
        Assert.Contains("100% of chart peak", history.Days[^1].Tooltip);

        MacLocalization.Apply(CultureInfo.GetCultureInfo("zh-CN"), CultureInfo.InvariantCulture);
        var chinese = Home();
        // NativeTokenPanel creates its segment labels and accessibility text with the page.
        Assert.False(chinese.CanUpdateInPlace(english));
        var result = Assert.Single(chinese.Parts.OfType<TokenPanel>());
        Assert.Same(selection, result.Selection);
        Assert.True(result.Selection.Summary);
        Assert.Equal(11, result.Selection.Index(result.History));
        Assert.Equal("今天", result.History.Days[^1].DateLabel);
        Assert.Contains("图表峰值的 100%", result.History.Days[^1].Tooltip);
        Assert.Equal(("最长任务时长", "22 小时 48 分钟"), result.History.Metrics[2]);
        Assert.Same(result.History, plugins.Tokens(Now)!.Value.History);
        Assert.Single(runs);
        Assert.False(source.Stopped);
        Assert.Equal(0, source.Refreshes);
    }

    [Fact]
    public void LanguageChangeRefreshesSessionSummaryWithoutResettingNamesOrClocks()
    {
        MacLocalization.Apply(CultureInfo.GetCultureInfo("en-US"), CultureInfo.InvariantCulture);
        var reader = new ActivityPanelTests.Reader();
        var activity = new MacActivityState
        {
            Sessions = [new("ask", "a", CodexTurnStatus.WaitingForAnswer), new("run", "b", CodexTurnStatus.Running)],
            Titles = reader
        };
        using var list = new MacSessionList(() => { });
        list.Update(activity, Now);
        var before = list.Page(Now, true)!;
        Assert.Equal("Session 01", before.Rows[0].Details.Title);
        Assert.Equal("Title run", before.Rows[1].Details.Title);
        Assert.Contains("Running × 1", list.Summary);

        MacLocalization.Apply(CultureInfo.GetCultureInfo("zh-CN"), CultureInfo.InvariantCulture);
        var later = Now.AddSeconds(7);
        list.Update(activity, later);
        var after = list.Page(later, true)!;
        Assert.Equal("\n等待回答 × 1，运行中 × 1", list.Summary);
        Assert.Equal("会话 01", after.Rows[0].Details.Title);
        Assert.Equal("Title run", after.Rows[1].Details.Title);
        Assert.Equal("运行中 7 秒", after.Rows[1].Details.Status);
        Assert.Single(reader.Calls);
        Assert.False(reader.Token.IsCancellationRequested);
    }
}
