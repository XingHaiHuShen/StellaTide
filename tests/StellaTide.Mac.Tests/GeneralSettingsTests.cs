using System.Globalization;
using StellaTide.Application;
using StellaTide.Infrastructure.Settings;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Mac.Views;
using static StellaTide.Mac.Tests.PanelLayoutChecks;

namespace StellaTide.Mac.Tests;

public sealed class GeneralSettingsTests
{
    private static QuotaPanel Quota => new("30%", "", "Pro", "", "", [], MenuMode.Weekly,
        [MenuMode.FiveHours, MenuMode.Weekly, MenuMode.Lowest, MenuMode.Icon]);

    [Fact]
    public void ExistingMenuPreferenceSurvivesAndDefaultsFollowTheSystem()
    {
        var keys = new List<string>();
        var saved = MacGeneralPreferences.Load(key =>
        {
            keys.Add(key);
            return key == "MenuDisplayMode" ? 3 : 0;
        });
        Assert.Equal(new MacGeneralPreferences(Mode: MenuMode.Icon), saved);
        Assert.Equal(4, keys.Distinct().Count());
        Assert.DoesNotContain(keys, key => key.Contains("Login", StringComparison.OrdinalIgnoreCase));
        var next = saved.With(GeneralOption.Theme, (int)ThemePreference.Dark)
            .With(GeneralOption.Language, (int)LanguagePreference.English)
            .With(GeneralOption.Time, (int)TimeFormatPreference.TwelveHour);
        Assert.Equal(new MacGeneralPreferences(MenuMode.Icon, ThemePreference.Dark, LanguagePreference.English,
            TimeFormatPreference.TwelveHour), next);
        foreach (var option in Enum.GetValues<GeneralOption>())
        foreach (var invalid in new long[] { -1, 4, 1L << 32, long.MaxValue })
        {
            Assert.Equal(next, next.With(option, invalid));
            Assert.Equal(new MacGeneralPreferences(), MacGeneralPreferences.Load(_ => invalid));
        }
    }

    [Theory]
    [InlineData("zh-CN", "通用", "登录时打开星汐", "取消申请", "菜单栏仅显示图标")]
    [InlineData("en-US", "General", "Open StellaTide at login", "Cancel request", "Show only the menu bar icon")]
    public void BothLanguagesCoverEveryLoginStateAndDisableEditsDuringHandoff(string culture, string title,
        string launch, string cancel, string icon)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            var preferences = new MacGeneralPreferences(MenuMode.FiveHours, ThemePreference.Dark,
                LanguagePreference.SimplifiedChinese, TimeFormatPreference.TwelveHour);
            foreach (var status in Enum.GetValues<MacLoginStatus>())
            foreach (var issue in Enum.GetValues<MacLoginIssue>())
            foreach (var locked in new[] { false, true })
            {
                var login = new MacLoginState(status, issue);
                var page = GeneralSettingsPanel.Build(Quota, preferences, login, locked);
                CheckBounds(page);
                Assert.Contains(page.Parts.OfType<Caption>(), text => text.Value == title);
                Assert.Equal(!locked, Button(page, Command.Settings).Enabled);
                Assert.Equal(!locked, Button(page, Command.LoginSettings).Enabled);
                var action = Button(page, login.CanDisable ? Command.DisableLogin : Command.EnableLogin);
                Assert.Equal(!locked && (login.CanEnable || login.CanDisable), action.Enabled);
                if (status == MacLoginStatus.RequiresApproval)
                {
                    Assert.Equal(cancel, action.Name);
                    Assert.Null(action.Checked);
                }
                else
                {
                    Assert.Equal(launch, action.Name);
                    Assert.Equal(status == MacLoginStatus.Enabled, action.Checked);
                }
                var pickers = page.Parts.OfType<GeneralPicker>().ToArray();
                Assert.Equal([GeneralOption.Quota, GeneralOption.Theme, GeneralOption.Language, GeneralOption.Time],
                    pickers.Select(picker => picker.Option));
                Assert.Equal([(int)MenuMode.Weekly, (int)preferences.Theme, (int)preferences.Language,
                    (int)preferences.TimeFormat], pickers.Select(picker => picker.Selected));
                Assert.DoesNotContain(pickers[0].Choices, choice => choice.Value == (int)MenuMode.Icon);
                Assert.Equal(icon, Button(page, Command.ToggleIconOnly).Name);
                Assert.Equal(!locked, Button(page, Command.ToggleIconOnly).Enabled);
                foreach (var picker in pickers)
                {
                    Assert.NotEmpty(picker.Label);
                    Assert.Equal(!locked, picker.Allows(picker.Selected));
                    Assert.False(picker.Allows(-1));
                    Assert.False(picker.Allows(1L << 32));
                    Assert.Contains(picker.Choices, choice => choice.Value == picker.Selected);
                }
                Assert.True(page.CanUpdateInPlace(GeneralSettingsPanel.Build(Quota, preferences, login, locked)));
                Assert.False(page.CanUpdateInPlace(GeneralSettingsPanel.Build(Quota, preferences, login, !locked)));
            }
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Fact]
    public void TemporaryQuotaFallbackIsNeverSavedWhenChangingAnotherPicker()
    {
        var preferences = new MacGeneralPreferences(Mode: MenuMode.FiveHours);
        var fallback = Quota with { Options = [MenuMode.Weekly, MenuMode.Icon] };
        var page = GeneralSettingsPanel.Build(fallback, preferences, new(), false);
        var picker = Assert.Single(page.Parts.OfType<GeneralPicker>(), x => x.Option == GeneralOption.Quota);
        Assert.False(picker.Allows((int)MenuMode.FiveHours));
        Assert.Equal((int)MenuMode.Weekly, picker.Selected);
        Assert.Equal(MenuMode.FiveHours, preferences.With(GeneralOption.Time, 1).Mode);
        Assert.False(page.CanUpdateInPlace(GeneralSettingsPanel.Build(Quota, preferences, new(), false)));
    }

    [Theory]
    [InlineData("zh-Hans", LanguagePreference.System, "zh-CN")]
    [InlineData("zh_CN", LanguagePreference.System, "zh-CN")]
    [InlineData("en", LanguagePreference.System, "en-US")]
    [InlineData("en", LanguagePreference.SimplifiedChinese, "zh-CN")]
    [InlineData("zh-Hans", LanguagePreference.English, "en-US")]
    [InlineData(null, LanguagePreference.System, "zh-CN")]
    public void UserChoiceOverridesTheBundleLanguageUntilSystemIsReselected(
        string? system, LanguagePreference selected, string expected)
    {
        var fallback = CultureInfo.GetCultureInfo("zh-CN");
        Assert.Equal(expected, MacLocalization.DisplayCulture(selected, system, fallback).Name);
    }

    [Theory]
    [InlineData("en_US", "HH:mm", false)]
    [InlineData("en_CA", "HH 'h' mm", false)]
    [InlineData("en_US", "'h' HH:mm", false)]
    [InlineData("fr_CA", "h:mm a", true)]
    [InlineData("zh_CN@calendar=gregorian", "ah:mm", true)]
    [InlineData("en_GB", "h:mm a", true)]
    public void AutomaticTimeUsesTheSystemHourCycleEvenWhenUiLanguageDiffers(
        string region, string template, bool twelve)
    {
        var regional = MacLocalization.RegionalClock(CultureInfo.InvariantCulture, region, template);
        var time = new DateTimeOffset(2030, 1, 1, 21, 34, 22, TimeSpan.Zero);
        foreach (var text in new[] { TimeTextFormatter.FormatTime(time, windowsRegionalCulture: regional),
                                     TimeTextFormatter.FormatTimeWithSeconds(time, windowsRegionalCulture: regional) })
        {
            Assert.Contains(twelve ? "9" : "21", text);
            Assert.Contains("34", text);
        }
    }

    [Fact]
    public void OnlyBaseAppearancesAreAssignedSoAppKitCanApplySystemContrast()
    {
        Assert.Null(MacGeneralPreferences.AppearanceName(ThemePreference.System));
        Assert.Equal("NSAppearanceNameDarkAqua", MacGeneralPreferences.AppearanceName(ThemePreference.Dark));
        Assert.Equal("NSAppearanceNameAqua", MacGeneralPreferences.AppearanceName(ThemePreference.Light));
    }
}
