using System.Globalization;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Mac.Views;
using StellaTide.Views.ViewModels;
using static StellaTide.Mac.Tests.PanelLayoutChecks;

namespace StellaTide.Mac.Tests;

[Collection(nameof(MacLocalizationTests))]
public sealed class SourcePanelTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(30);
    private static readonly AntigravityBucket Five = new("sample-five", AntigravityPeriod.FiveHours,
        .95, null, Now.AddHours(3), false);
    private static readonly AntigravityBucket Week = new("sample-week", AntigravityPeriod.Weekly,
        .39, null, Now.AddDays(3.5), false);
    private static readonly SourcePreferences Both = new(true, true);
    private static readonly MacActivityState Activity = new()
    {
        Sessions = [new("synthetic", "turn", CodexTurnStatus.Running),
            new("another", "task", CodexTurnStatus.WaitingForApproval)]
    };

    private static QuotaPanel Codex => new("72%", "Codex quota · 72%", "Enterprise", "Updated", "",
        [QuotaRow.From(new("5h", 28, 300, Now.AddHours(2)), Now),
            QuotaRow.From(new("week", 10, 10080, Now.AddDays(5)), Now)],
        MenuMode.FiveHours, [MenuMode.FiveHours, MenuMode.Weekly, MenuMode.Lowest, MenuMode.Icon]);

    internal static SourcePanelState BothSources => new(Both, new(new([Week, Five],
        [Week with { ResetsAt = null }, Five with { ResetsAt = null }]), Now), QuotaSource.Antigravity);

    internal static PanelLayout Home(SourcePanelState state, int availableHeight = 600, MacActivityState? activity = null) =>
        PanelLayout.Build(Codex, new(Refreshing: false), false, null, false,
            activity: activity ?? Activity, tokens: (TokenHistory.From(null, new(2030, 1, 1)), new()),
            credits: new(new(true, false, "314159"), null, null, []), now: Now, availableHeight: availableHeight,
            sources: state);

    private static GeneralPicker Picker(PanelLayout page, GeneralOption option) =>
        Assert.Single(page.Parts.OfType<GeneralPicker>(), p => p.Option == option);

    private static PanelLayout General(SourcePanelState state) =>
        GeneralSettingsPanel.Build(Codex, new(), new(MacLoginStatus.RequiresApproval), false, sources: state);

    internal static PanelLayout[] BilingualPages()
    {
        var both = BothSources;
        var agy = both with { Preferences = Both.Pin(QuotaSource.Antigravity) };
        var none = both with { Preferences = new(false, false) };
        var setup = both with { Preferences = SourcePreferences.NewInstall, InvalidSettings = true };
        var error = agy with { Antigravity = new(Error: AntigravityError.NotFound) };
        var count = agy with { Antigravity = new(new([Five with { RemainingFraction = null, RemainingAmount = 0 }], []), Now) };
        var missing = agy with { IconOnly = true, Antigravity = new(new([Five], []), Now),
            Preferences = Both.Pin(AntigravityGroup.ThirdParty, DisplayedLimitPreference.Weekly) };
        return
        [
            Home(both with { Viewing = QuotaSource.Codex }),
            Home(both with { Viewing = QuotaSource.Codex }, 160),
            Home(agy with { ThirdPartyExpanded = true }),
            Home(agy with { GeminiExpanded = false }),
            Home(agy with { Preferences = Both.Enable(QuotaSource.Codex, false) }),
            Home(count), Home(none), Home(error), Home(missing), Home(agy with { OverviewEnabled = false }),
            General(agy), General(none), General(missing),
            General(agy with { Preferences = Both.Pin(AntigravityGroup.Gemini, DisplayedLimitPreference.MostConstrained),
                Antigravity = new(new([Week], []), Now) }),
            SourceSettingsPanel.Build(setup, new(), false),
            SourceSettingsPanel.Build(error, new(Refreshing: false), false)
        ];
    }

    [Fact]
    public void BrowsingDoesNotChangeTheMenuAndEachSourceShowsOnlyItsOwnModules()
    {
        var other = BothSources;
        var codex = other with { Viewing = QuotaSource.Codex };
        Assert.Equal("Codex 72%", other.Menu(Codex).Title);
        Assert.Equal(other.Menu(Codex), codex.Menu(Codex));
        var first = Home(codex);
        var second = Home(other);
        Assert.Equal(Button(first, Command.GeneralSettings).Name, Button(second, Command.GeneralSettings).Name);
        Assert.True(Button(first, Command.ViewCodex).Selected);
        Assert.True(Button(second, Command.ViewAntigravity).Selected);
        Assert.Single(first.Parts.OfType<TokenPanel>());
        Assert.Single(first.Parts.OfType<CreditLink>());
        Assert.Equal("pin.fill", Button(first, Command.PinCodexFiveHour).Symbol);
        Assert.Equal("pin", Button(first, Command.PinCodexWeekly).Symbol);
        Assert.DoesNotContain(second.Parts, p => p is TokenPanel or CreditLink or Control { Action: Command.Credits });
        Assert.DoesNotContain(second.Parts.OfType<Caption>(), c => c.Value is "Enterprise" or "72%" or "314159");
        Assert.Equal([CodexTurnStatus.WaitingForApproval, CodexTurnStatus.Running],
            Button(second, Command.Sessions).SessionStates);
        Assert.DoesNotContain(second.Parts.OfType<Caption>(), c => c.Style == LabelStyle.Session);
        Assert.True(Button(second, Command.ToggleThirdParty).Enabled);
        Assert.Equal([95d, 39d], second.Parts.OfType<Meter>().Select(m => m.Row.Remaining));
        Assert.Equal(50, second.Parts.OfType<Meter>().Last().Row.Pace);
        var expanded = Home(other with { ThirdPartyExpanded = true });
        Assert.Equal(4, expanded.Parts.OfType<Meter>().Count());
        Assert.All(expanded.Parts.OfType<Meter>().Skip(2), meter =>
        {
            Assert.Equal(Strings.Get("Usage_ResetUnavailable"), meter.Row.Reset);
            Assert.Null(meter.Row.Pace);
        });
        Assert.Equal(2, Home(other with { GeminiExpanded = false, ThirdPartyExpanded = true }).Parts.OfType<Meter>().Count());
    }

    [Fact]
    public void UnavailableGeminiYieldsToThirdPartyUntilTheUserChoosesOtherwise()
    {
        var state = BothSources with
        {
            Preferences = Both.Pin(QuotaSource.Antigravity),
            Antigravity = new(new([Five with { Disabled = true }], [Week with { RemainingFraction = 0 }]), Now)
        };
        var layout = Home(state);
        Assert.StartsWith("▸", Button(layout, Command.ToggleGemini).Name);
        Assert.StartsWith("▾", Button(layout, Command.ToggleThirdParty).Name);
        Assert.Equal(0, Assert.Single(layout.Parts.OfType<Meter>()).Row.Remaining);
        Assert.Contains("—", state.Menu(Codex).Title);

        var manual = Home(state with
        {
            GeminiExpanded = true, ThirdPartyExpanded = false,
            Antigravity = state.Antigravity with { Refreshing = true }
        });
        Assert.StartsWith("▾", Button(manual, Command.ToggleGemini).Name);
        Assert.StartsWith("▸", Button(manual, Command.ToggleThirdParty).Name);
        Assert.Empty(manual.Parts.OfType<Meter>());
    }

    [Fact]
    public void ThirdPartyOnlyOpensItsOwnQuotaWithoutMovingTheMissingGeminiPin()
    {
        var state = BothSources with
        {
            Preferences = Both.Pin(QuotaSource.Antigravity),
            Antigravity = new(new([], [Week with { ResetsAt = null }]), Now)
        };
        var layout = Home(state);
        Assert.Equal(39, Assert.Single(layout.Parts.OfType<Meter>()).Row.Remaining);
        Assert.Equal("pin", Button(layout, Command.PinThirdPartyWeekly).Symbol);
        Assert.Contains("—", state.Menu(Codex).Title);
        Assert.DoesNotContain(layout.Parts, part => part is Control { Action: Command.ToggleGemini });
        Assert.Empty(Home(state with { ThirdPartyExpanded = false }).Parts.OfType<Meter>());
    }

    [Fact]
    public void BrowsingCodexPreservesAnAntigravityPinAndTheRefreshTargetFollowsTheTab()
    {
        var agy = BothSources with { Preferences = Both.Pin(QuotaSource.Antigravity),
            Antigravity = BothSources.Antigravity with { Refreshing = true } };
        var codex = agy with { Viewing = QuotaSource.Codex };
        Assert.Equal(agy.Menu(Codex), codex.Menu(Codex));
        Assert.Contains("95%", codex.Menu(Codex).Title);
        Assert.False(Button(Home(agy), Command.Refresh).Enabled);
        Assert.True(Button(Home(codex), Command.Refresh).Enabled);
        Assert.Equal("pin", Button(Home(codex), Command.PinCodexFiveHour).Symbol);
        var hidden = agy with { OverviewEnabled = false };
        Assert.True(Button(Home(hidden), Command.PluginSettings).Enabled);
        Assert.Equal(agy.Menu(Codex), hidden.Menu(Codex));
        Assert.Empty(Home(hidden).Parts.OfType<Meter>());
        Assert.True(Picker(General(hidden), GeneralOption.Period).Allows((int)DisplayedLimitPreference.Weekly));
        var busy = agy with { Busy = true };
        Assert.All(SourceSettingsPanel.Build(busy, new(), false).Parts.OfType<Control>(), c => Assert.False(c.Enabled));
        Assert.All(General(busy).Parts.OfType<GeneralPicker>(), p => Assert.False(p.Enabled));
        Assert.False(Button(Home(busy), Command.ViewCodex).Enabled);
        Assert.False(Button(Home(busy), Command.PinGeminiFiveHour).Enabled);
    }

    internal static readonly MacActivityState ManySessions = new()
    {
        Sessions = Enumerable.Range(0, 26).Select(index =>
            new CodexSessionActivity($"synthetic-{index}", "turn", CodexTurnStatus.Running)).ToArray()
    };

    [Fact]
    public void MoreThanTwentyFiveSessionsKeepTheSamePinAndSessionButtons()
    {
        var before = Home(BothSources);
        var after = Home(BothSources, activity: ManySessions);
        Assert.True(after.CanUpdateInPlace(before));
        var button = Button(after, Command.Sessions);
        Assert.Equal(26, button.SessionStates!.Length);
        Assert.Contains("26", button.Name);
        Assert.Equal(Button(before, Command.PinGeminiFiveHour), Button(after, Command.PinGeminiFiveHour));
        Assert.DoesNotContain(Home(BothSources, activity: new()).Parts, p => p is Control { Action: Command.Sessions });
    }

    [Fact]
    public void PinUpdatesLeaveTheRowAndHitTargetInPlaceAndIconOnlyKeepsThePreference()
    {
        var before = BothSources with { ThirdPartyExpanded = true };
        var after = before with { Preferences = Both.Pin(AntigravityGroup.ThirdParty, DisplayedLimitPreference.Weekly) };
        var first = Home(before);
        var second = Home(after);
        Assert.True(second.CanUpdateInPlace(first));
        Assert.Equal(first.Parts.Select(p => p.Bounds), second.Parts.Select(p => p.Bounds));
        var pins = second.Parts.OfType<Control>().Where(c => c.PinArea != null).ToArray();
        Assert.Equal(4, pins.Length);
        Assert.Equal(Command.PinThirdPartyWeekly, Assert.Single(pins, p => p.Symbol == "pin.fill").Action);
        foreach (var pin in pins)
        {
            var row = pin.PinArea!.Value;
            Assert.InRange(pin.Bounds.X, row.X, row.X + row.Width - pin.Bounds.Width);
            Assert.InRange(pin.Bounds.Y, row.Y, row.Y + row.Height - pin.Bounds.Height);
            Assert.Single(second.Parts.OfType<Meter>(), m =>
                m.Bounds.X == row.X && m.Bounds.Width == row.Width &&
                m.Bounds.Y >= row.Y && m.Bounds.Y + m.Bounds.Height <= row.Y + row.Height);
        }
        Assert.Contains("39%", after.Menu(Codex).Title);
        Assert.Contains("Antigravity", after.Menu(Codex).Tooltip);
        var icon = after with { IconOnly = true };
        Assert.Empty(icon.Menu(Codex).Title);
        Assert.Equal(after.Menu(Codex).Tooltip, icon.Menu(Codex).Tooltip);
        Assert.True(Button(General(icon), Command.ToggleIconOnly).Checked);
        Assert.Equal((int)AntigravityGroup.ThirdParty, Picker(General(icon), GeneralOption.Group).Selected);
    }

    [Fact]
    public void CountsNeverCreateABarOrCompeteWithPercentages()
    {
        var count = Five with { RemainingFraction = null, RemainingAmount = 0, ResetsAt = null };
        var state = BothSources with { Preferences = Both.Pin(QuotaSource.Antigravity), Antigravity = new(new([count, Week], []), Now) };
        var home = Home(state);
        Assert.Single(home.Parts.OfType<Meter>());
        Assert.Contains(home.Parts.OfType<Caption>(), c => c.Value == AntigravityDisplay.Value(count));
        Assert.DoesNotContain("%", state.Menu(Codex).Title);
        Assert.Equal("pin.fill", Button(home, Command.PinGeminiFiveHour).Symbol);
        var general = General(state);
        Assert.DoesNotContain(general.Parts, p => p is GeneralPicker { Option: GeneralOption.Group });
        Assert.Equal(2, Picker(general, GeneralOption.Period).Choices.Length);
        Assert.False(Picker(general, GeneralOption.Period).Allows((int)DisplayedLimitPreference.MostConstrained));
    }

    [Fact]
    public void OnlyMissingFiveHoursCanBorrowWeeklyAndNoOtherGroupOrSourceIsSubstituted()
    {
        var only = BothSources with { Preferences = Both.Pin(QuotaSource.Antigravity), Antigravity = new(new([Week], []), Now) };
        Assert.Contains("39%", only.Menu(Codex).Title);
        var picker = Picker(General(only), GeneralOption.Period);
        Assert.Equal((int)DisplayedLimitPreference.FiveHour, picker.Selected);
        Assert.False(picker.Allows((int)DisplayedLimitPreference.FiveHour));
        Assert.True(picker.Allows((int)DisplayedLimitPreference.Weekly));
        Assert.Equal(DisplayedLimitPreference.FiveHour, only.Preferences.Window);
        Assert.Equal("pin", Button(Home(only), Command.PinGeminiWeekly).Symbol);
        var fixedWeek = only with { Preferences = Both.Pin(AntigravityGroup.Gemini, DisplayedLimitPreference.Weekly) };
        Assert.DoesNotContain(General(fixedWeek).Parts, p => p is GeneralPicker { Option: GeneralOption.Period });
        Assert.Equal("pin.fill", Button(Home(fixedWeek), Command.PinGeminiWeekly).Symbol);
        var disabled = only with { Antigravity = new(new([Five with { Disabled = true }, Week], []), Now) };
        Assert.Contains("—", disabled.Menu(Codex).Title);
        Assert.False(Picker(General(disabled), GeneralOption.Period).Allows((int)DisplayedLimitPreference.FiveHour));
        Assert.DoesNotContain(Home(disabled).Parts, p => p is Control { Action: Command.PinGeminiFiveHour });
        var missing = only with { Antigravity = new(new([], [Five, Week]), Now) };
        Assert.Contains("—", missing.Menu(Codex).Title);
        Assert.Contains(Home(missing).Parts, p => p is Caption { Style: LabelStyle.Warning });
        Assert.True(Button(Home(missing), Command.ToggleThirdParty).Enabled);
        Assert.True(Picker(General(missing), GeneralOption.Group).Allows((int)AntigravityGroup.ThirdParty));
        Assert.False(Picker(General(missing), GeneralOption.Group).Allows((int)AntigravityGroup.Gemini));
        Assert.Contains("95%", (only with { Antigravity = BothSources.Antigravity }).Menu(Codex).Title);
    }

    [Theory]
    [InlineData("en-US", "now weekly")]
    [InlineData("zh-CN", "暂显每周")]
    public void LowestKeepsItsSavedChoiceAndExplainsASinglePercentage(string culture, string fallback)
    {
        using var restore = new RestoreMacCulture();
        MacLocalization.Apply(CultureInfo.GetCultureInfo(culture), CultureInfo.InvariantCulture);
        var saved = Both.Pin(AntigravityGroup.Gemini, DisplayedLimitPreference.MostConstrained);
        var state = BothSources with { Preferences = saved, Antigravity = new(new([Week], []), Now) };
        var picker = Picker(General(state), GeneralOption.Period);
        Assert.Equal((int)saved.Window, picker.Selected);
        Assert.False(picker.Allows(picker.Selected));
        Assert.True(picker.Allows((int)DisplayedLimitPreference.Weekly));
        Assert.Contains(fallback, state.Footer(Codex));
        Assert.Contains("39%", state.Menu(Codex).Title);

        var both = state with { Antigravity = BothSources.Antigravity };
        Assert.True(Picker(General(both), GeneralOption.Period).Allows(picker.Selected));
        Assert.DoesNotContain(fallback, both.Footer(Codex));
        Assert.Equal(saved, both.Preferences);
    }

    [Fact]
    public void SetupDoesNotOfferQueriesAndEmptyStateKeepsUpdatesAndQuit()
    {
        var setup = BothSources with { Preferences = SourcePreferences.NewInstall, InvalidSettings = true };
        var intro = SourceSettingsPanel.Build(setup, new(), false);
        Assert.True(Button(intro, Command.SkipSources).Enabled);
        Assert.False(Button(intro, Command.FinishSources).Enabled);
        Assert.Contains(intro.Parts, p => p is Caption { Style: LabelStyle.Warning });
        var selected = setup with { Preferences = Both with { SetupComplete = false } };
        Assert.True(Button(SourceSettingsPanel.Build(selected, new(), false), Command.FinishSources).Enabled);
        Assert.Empty(selected.Menu(Codex).Title);
        Assert.DoesNotContain(Home(selected).Parts, p => p is Control { Action: Command.Sessions or Command.Refresh });
        Assert.DoesNotContain(intro.Parts, p => p is Control { Action: Command.RetryAgy or Command.ChooseAgy });
        var off = BothSources with { Preferences = new(false, false) };
        var home = Home(off);
        Assert.Empty(off.Menu(Codex).Title);
        Assert.True(Button(home, Command.Sources).Enabled);
        Assert.True(Button(home, Command.Settings).Enabled);
        Assert.True(Button(home, Command.Quit).Enabled);
        Assert.DoesNotContain(home.Parts, p => p is Meter or CreditLink or TokenPanel ||
            p is Control { Action: Command.Sessions or Command.Refresh });
        var settings = PanelLayout.Build(Codex, new(), true, "private", false, sources: off);
        Assert.True(Button(settings, Command.CheckUpdates).Enabled);
        Assert.DoesNotContain(settings.Parts, p => p is Control { Action: Command.ChooseCli or Command.ActivitySettings });
        Assert.DoesNotContain(settings.Parts, p => p is Caption { Value: "private" });
    }

    [Fact]
    public async Task AntigravityOnlyAndAllOffKeepModulePreferencesWithoutCodexActions()
    {
        await using var plugins = new MacPanelPlugins(7, _ => Assert.Fail(), _ => Assert.Fail());
        foreach (var enabled in new[] { true, false })
        {
            var state = BothSources with { Preferences = new(false, enabled, QuotaSource.Antigravity) };
            var home = Home(state);
            Assert.DoesNotContain(home.Parts, p => p is Control { Action: Command.ViewCodex or Command.ViewAntigravity
                or Command.Sessions or Command.Credits });
            var page = PluginSettingsPanel.Build(plugins.Catalog, false, sources: state);
            Assert.True(Button(page, Command.Sources).Enabled);
            var modules = page.Parts.OfType<PluginSwitch>().ToArray();
            Assert.Equal([PluginOption.Overview.Id, PluginOption.TokenActivity.Id, PluginOption.UsageAnalysis.Id],
                modules.Select(item => item.Id));
            Assert.All(modules, item => Assert.Equal(enabled, item.Enabled));
            Assert.All(modules, item => Assert.False(item.Checked));
            Assert.DoesNotContain(page.Parts, p => p is Control { Action: Command.ActivitySettings or Command.UsageSettings });
            Assert.Equal(7, plugins.Catalog.Selection.DisabledMask);
        }
    }

    [Fact]
    public async Task TokenSwitchesAreIndependentAndApplyToBothSourcesWithoutACodexSuffix()
    {
        var saves = new List<PluginSelection>();
        await using var plugins = new MacPanelPlugins(0, saves.Add, _ => Assert.Fail());
        var both = BothSources;
        var agy = both with { Preferences = Both.Enable(QuotaSource.Codex, false) };
        PluginSwitch Toggle(SourcePanelState state, PluginOption option)
        {
            var page = PluginSettingsPanel.Build(plugins.Catalog, false, sources: state);
            CheckBounds(page);
            return Assert.Single(page.Parts.OfType<PluginSwitch>(), s => s.Id == option.Id);
        }
        foreach (var option in new[] { PluginOption.TokenActivity, PluginOption.UsageAnalysis })
        {
            var toggle = Toggle(agy, option);
            Assert.True(toggle.Enabled);
            Assert.Equal(option == PluginOption.TokenActivity, toggle.Checked);
            Assert.Equal(MacText.Localize(option.TitleResourceKey), Toggle(both, option).Name);
            Assert.Equal(Toggle(both, option).Name, toggle.Name);
            Assert.False(Toggle(agy with { Busy = true }, option).Enabled);
            plugins.SetEnabled(toggle.Id, !toggle.Checked);
            Assert.Equal(!toggle.Checked, Toggle(both, option).Checked);
        }
        Assert.Collection(saves, off => Assert.Equal(default, TokenModules.From(off)),
            analysis => Assert.Equal(new TokenModules(false, true), TokenModules.From(analysis)));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    public void BrandStaysCenteredWithSessionsCreditsPlansOrNoSources(string culture)
    {
        using var restore = new RestoreMacCulture();
        MacLocalization.Apply(CultureInfo.GetCultureInfo(culture), CultureInfo.InvariantCulture);
        var codex = BothSources with { Viewing = QuotaSource.Codex };
        var compact = Home(codex, 160);
        var regular = Home(codex, activity: new());
        var logo = Assert.Single(regular.Parts.OfType<Logo>()).Bounds;
        var title = Assert.Single(regular.Parts.OfType<Caption>(), c => c.Style == LabelStyle.Heading).Bounds;
        Assert.Equal(PanelLayout.Width / 2d, (logo.X + title.X + title.Width) / 2);
        foreach (var page in new[] { regular, compact, Home(BothSources), Home(BothSources, activity: ManySessions),
            Home(BothSources with { Preferences = new(false, false) }) })
        {
            CheckBounds(page);
            Assert.Equal(logo, Assert.Single(page.Parts.OfType<Logo>()).Bounds);
            Assert.Equal(title, Assert.Single(page.Parts.OfType<Caption>(), c => c.Style == LabelStyle.Heading).Bounds);
            Assert.True(Button(page, Command.Settings).Bounds.X > title.X + title.Width);
        }
        Assert.True(Button(compact, Command.Sessions).Bounds.X < logo.X);
        Assert.True(Button(compact, Command.Credits).Bounds.X > title.X + title.Width);
        Assert.True(Button(compact, Command.Refresh).Bounds.X > title.X + title.Width);
        Assert.Contains(compact.Parts, part => part is Caption { Value: "Codex · Enterprise" });
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    public void AntigravityPeriodsShareOneRowPerGroupAndUseTheWholeWidthWhenAlone(string culture)
    {
        using var restore = new RestoreMacCulture();
        MacLocalization.Apply(CultureInfo.GetCultureInfo(culture), CultureInfo.GetCultureInfo("en-US"));
        var layout = Home(BothSources with { ThirdPartyExpanded = true });
        CheckBounds(layout);
        var pairs = layout.Parts.OfType<Meter>().GroupBy(meter => meter.Bounds.Y).ToArray();
        Assert.Equal(2, pairs.Length);
        Assert.Contains("\n", pairs[0].First().Row.Reset);
        foreach (var pair in pairs)
        {
            var columns = pair.ToArray();
            Assert.Equal([95d, 39d], columns.Select(m => m.Row.Remaining));
            var left = columns[0].Bounds;
            var right = columns[1].Bounds;
            Assert.Equal(left.Width, right.Width);
            Assert.True(left.X + left.Width < right.X);
            Assert.Equal(PanelLayout.Width, left.X + right.X + right.Width);
            foreach (var column in columns)
                Assert.Contains(layout.Parts.OfType<Caption>(), c => c.Value == column.Row.Reset &&
                    c.Bounds.X == column.Bounds.X && c.Bounds.Width == column.Bounds.Width && c.Bounds.Height >= 36);
        }
        var only = Home(BothSources with { Antigravity = new(new([Week], []), Now) });
        var full = Assert.Single(only.Parts.OfType<Meter>()).Bounds;
        Assert.Equal(PanelLayout.Width, full.Width + 2 * full.X);
        Assert.True(full.Width > 2 * pairs[0].First().Bounds.Width);
        Assert.Equal(full.Width, Button(only, Command.PinGeminiWeekly).PinArea!.Value.Width);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    public void BothLanguagesCoverErrorsAndKeepEveryControlInsideTheDocument(string culture)
    {
        using var restore = new RestoreMacCulture();
        MacLocalization.Apply(CultureInfo.GetCultureInfo(culture), CultureInfo.InvariantCulture);
        foreach (var layout in BilingualPages()) CheckBounds(layout);
        foreach (var error in Enum.GetValues<AntigravityError>())
        {
            var problem = AntigravityDisplay.Problem(error);
            Assert.False(problem.StartsWith("Antigravity_", StringComparison.Ordinal));
            var state = BothSources with { Preferences = Both.Pin(QuotaSource.Antigravity),
                Antigravity = BothSources.Antigravity with { Error = error } };
            var home = Home(state);
            CheckBounds(home);
            Assert.Empty(home.Parts.OfType<Meter>());
            Assert.Contains(home.Parts.OfType<Caption>(), c => c.Value == problem);
            Assert.True(Button(home, Command.Sources).Enabled);
            Assert.Contains("—", state.Menu(Codex).Title);
            Assert.DoesNotContain("72%", state.Menu(Codex).Title);
            Assert.DoesNotContain(General(state).Parts,
                p => p is GeneralPicker { Option: GeneralOption.Group or GeneralOption.Period });
            var page = SourceSettingsPanel.Build(state, new(), false);
            CheckBounds(page);
            Assert.True(Button(page, Command.RetryAgy).Enabled);
            Assert.True(Button(page, Command.ChooseAgy).Enabled);
            Assert.False(Button(page, Command.AutomaticAgy).Enabled);
            Assert.All(SourceSettingsPanel.Build(state, new(), true).Parts.OfType<Control>(), c => Assert.False(c.Enabled));
        }
    }
}
