using StellaTide.Application;
using StellaTide.Application.Updates;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Mac.Views;

namespace StellaTide.Mac.Tests;

public sealed class PanelViewportTests
{
    internal static PanelLayout[] ShortScreenPages()
    {
        var quota = new QuotaPanel("75%", "", "", "Sync", "", [new("Weekly", 75, "Reset", null)],
            MenuMode.Weekly, [MenuMode.Weekly, MenuMode.Icon]);
        var reading = new Reading(Refreshing: false);
        var now = DateTimeOffset.UnixEpoch;
        var state = MacResetPanelTests.Ready(now);
        var release = new UpdateRelease(new(1, 0, 0), "Example", 1024, new string('a', 64),
            new Uri("https://example.invalid/sample.zip")) { ChineseNotes = "示例" };
        var plugins = new MacPanelPlugins(0, _ => Assert.Fail(), _ => Assert.Fail());
        try
        {
            return
            [
                PanelLayout.Build(quota, reading, false, null, false, availableHeight: 160),
                PanelLayout.Build(quota, reading, true, null, false, new UpdateState(UpdateStage.Available, release)),
                GeneralSettingsPanel.Build(quota, new(), new(MacLoginStatus.Enabled), false),
                PluginSettingsPanel.Build(plugins.Catalog, false),
                PluginSettingsPanel.Usage(state, false),
                CreditPanel.Build(state.Source!.ReadOnlyDetails!, quota, now, state: state),
                ActivitySetupPanel.Build(new(Preview: new(ActivityHookChangeKind.Install, true, "Example")))
            ];
        }
        finally { plugins.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    [Fact]
    public void ShortScreensBoundTheViewportWithoutCompressingTheDocument()
    {
        foreach (var page in ShortScreenPages())
        {
            PanelLayoutChecks.CheckBounds(page);
            Assert.True(page.Height > 160);
            Assert.Equal(160, PanelViewport.Height(page.Height, 160));
            Assert.Equal(page.Height, PanelViewport.Height(page.Height, 600));
        }
    }

    [Theory]
    [InlineData(0, 1080, 1080d, 600)]
    [InlineData(0, 624, 624d, 600)]
    [InlineData(44.5, 573.5, 640d, 549)]
    [InlineData(-800, 573.5, -226.5, 549)]
    [InlineData(1200, 573.5, 1773.5, 549)]
    [InlineData(0, 500, 478d, 454)]
    [InlineData(0, 500, null, 476)]
    [InlineData(0, 500, -10d, 476)]
    [InlineData(0, 23, 23d, 1)]
    [InlineData(0, double.NaN, 0d, 600)]
    [InlineData(0, 0, null, 600)]
    public void UsesAvailablePointsOnTheAnchorDisplay(double bottom, double visibleHeight, double? menu, int expected)
    {
        Assert.Equal(expected, PanelViewport.AvailableHeight(new(-1440, bottom, 1440, visibleHeight), menu));
    }

    [Fact]
    public void ResizingKeepsTheTopOffsetWithinTheNewPage()
    {
        double top = PanelViewport.OppositeOffset(540, 320, 148.5);
        Assert.Equal(71.5, top);
        Assert.Equal(148.5, PanelViewport.OppositeOffset(540, 320, top));
        Assert.Equal(218.5, PanelViewport.OppositeOffset(600, 310, top));
        Assert.Equal(0, PanelViewport.OppositeOffset(350, 310, top));
        Assert.Equal(0, PanelViewport.OppositeOffset(300, 310, top));
        Assert.Equal(230, PanelViewport.OppositeOffset(540, 310, -12));
    }

    [Fact]
    public void FocusFollowsTheSameEnabledControlAcrossAReflow()
    {
        var toggle = new PluginSwitch(default, 2, "Module", false, true);
        var credit = new CreditLink(default, "Credits", "12", "12", true);
        var page = new PanelLayout(300,
        [
            toggle with { Id = 1 }, new Control(default, "Credits", Command.Credits),
            toggle with { Checked = true }, new Control(default, "Disabled", Command.Settings, Enabled: false)
        ]);
        Assert.Equal(2, PanelViewport.RestoredFocus(page, toggle));
        Assert.Equal(1, PanelViewport.RestoredFocus(page, credit));
        Assert.Equal(-1, PanelViewport.RestoredFocus(page, new Control(default, "Settings", Command.Settings)));
        Assert.Equal(-1, PanelViewport.RestoredFocus(page, new Control(default, "Refresh", Command.Refresh)));
    }

    [Fact]
    public void AGeneralSettingKeepsFocusOnItsPickerOrLoginCheckbox()
    {
        var picker = new GeneralPicker(default, GeneralOption.Theme, "Theme", 0, [], true);
        var login = new Control(default, "Launch at login", Command.EnableLogin, Checked: false);
        var page = new PanelLayout(300,
        [
            picker with { Option = GeneralOption.Quota }, picker with { Selected = 1 },
            new Control(default, "Cancel request", Command.DisableLogin),
            login with { Action = Command.DisableLogin, Checked = true }
        ]);
        Assert.Equal(1, PanelViewport.RestoredFocus(page, picker));
        Assert.Equal(3, PanelViewport.RestoredFocus(page, login));
    }

    [Fact]
    public void ChangingAccountDoesNotTransferFocusToAReplacementReset()
    {
        var now = DateTimeOffset.UnixEpoch;
        var quota = new QuotaPanel("", "", "", "Sync", "", [], MenuMode.Icon, []);
        PanelLayout Details()
        {
            var state = MacResetPanelTests.Ready(now);
            return CreditPanel.Build(state.Source!.ReadOnlyDetails!, quota, now, state: state);
        }
        var original = Details();
        int index = original.Parts.FindIndex(part => part is Control { Action: Command.UseReset });
        Assert.True(index >= 0);
        Assert.Equal(index, PanelViewport.RestoredFocus(original, original.Parts[index]));
        Assert.Equal(-1, PanelViewport.RestoredFocus(Details(), original.Parts[index]));
    }
}
