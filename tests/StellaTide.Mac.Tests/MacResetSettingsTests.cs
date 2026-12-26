using System.Globalization;
using StellaTide.Application;
using StellaTide.Mac.Views;
using static StellaTide.Mac.Tests.PanelLayoutChecks;

namespace StellaTide.Mac.Tests;

public sealed class MacResetSettingsTests
{
    private const string Private = "synthetic-private";
    private static readonly AutoResetState Off = new(true, false, null, false, null) { AccountGeneration = Private + "-account" };
    private static readonly AutoResetState On = Off with { Enabled = true };
    private static readonly DateTimeOffset Due = new(new DateTime(2030, 12, 30, 19, 15, 47, DateTimeKind.Local));

    private static PanelLayout Usage(MacResetState state, bool handingOff = false)
    {
        var page = PluginSettingsPanel.Usage(state, handingOff);
        CheckBounds(page);
        Assert.Empty(page.Parts.OfType<PluginSwitch>());
        Assert.DoesNotContain(page.Parts.OfType<Caption>(), caption => caption.Value.Contains(Private, StringComparison.Ordinal));
        Assert.DoesNotContain(page.Parts.OfType<Control>(), button => button.Name.Contains(Private, StringComparison.Ordinal) ||
            button.AccessibleName?.Contains(Private, StringComparison.Ordinal) == true);
        return page;
    }

    private static string Labels(PanelLayout page) => string.Join('\n', page.Parts.OfType<Caption>().Select(c => c.Value));

    [Theory]
    [InlineData("zh-CN", "模块", "用量", "临期自动重置", "返回")]
    [InlineData("en-US", "MODULES", "USAGE", "Auto-use expiring resets", "Back")]
    public async Task UsageIsAvailableWithAllModulesHiddenAndUsesPerAccountConsent(
        string language, string modules, string usage, string title, string back)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            await using var plugins = new MacPanelPlugins(7, _ => Assert.Fail(), _ => Assert.Fail());
            var home = PluginSettingsPanel.Build(plugins.Catalog, handingOff: false);
            CheckBounds(home);
            Assert.All(home.Parts.OfType<PluginSwitch>(), item => Assert.False(item.Checked));
            Assert.Equal(usage, Button(home, Command.UsageSettings).Name);
            Assert.True(Button(home, Command.UsageSettings).Enabled);
            Assert.Equal(back, Button(home, Command.Settings).Name);

            var page = Usage(new(Off, Ready: true));
            Assert.Equal(modules, Button(page, Command.PluginSettings).Name);
            Assert.True(Button(page, Command.PluginSettings).Enabled);
            Assert.Equal(back, Button(page, Command.Settings).Name);
            var toggle = Button(page, Command.ToggleAutoReset);
            Assert.Equal(title, toggle.Name);
            Assert.False(toggle.Checked);
            Assert.True(toggle.Enabled);
            Assert.Same(Off, toggle.AutoReset);
            var labels = Labels(page);
            bool zh = language == "zh-CN";
            Assert.Contains(zh ? "默认关闭" : "Off by default", labels);
            Assert.Contains(zh ? "60 秒" : "60 seconds", labels);
            Assert.Contains(zh ? "通用额度" : "general quota", labels);
            Assert.Contains(zh ? "一台设备" : "one device", labels);
            Assert.Contains(zh ? "隐藏首页模块" : "Hiding home modules", labels);

            var next = On with { NextAttemptAt = Due.ToUniversalTime(), LastResult = RateLimitResetUseStatus.TimedOut };
            var schedule = Labels(Usage(new(next, Ready: true)));
            Assert.Contains(zh ? "下次检查 · 2030年12月30日" : "Next check · Dec 30, 2030", schedule);
            var pending = Usage(new(next, Ready: true, Pending: true)
            {
                Original = new(Private + "-card", Due.AddSeconds(30), 1, Due.AddSeconds(-1))
            });
            Assert.True(Button(pending, Command.ToggleAutoReset).Checked);
            Assert.Same(next, Button(pending, Command.ToggleAutoReset).AutoReset);
            var messages = Labels(pending);
            Assert.Contains(zh ? "下次自动重试" : "Next automatic retry", messages);
            Assert.Contains(TimeTextFormatter.FormatTimeWithSeconds(Due), messages);
            Assert.Contains(zh ? "用卡结果待确认" : "Reset unconfirmed", messages);
            Assert.Contains(zh ? "原请求" : "original request", messages);
            Assert.Contains(zh ? "超时" : "timed out", messages);
            Assert.Equal(7, plugins.Catalog.Selection.DisabledMask);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Fact]
    public void CountOnlyManualAndExpiredAttemptsNeverAdvertiseAnAutomaticRetry()
    {
        var pending = new MacResetState(On with { NextAttemptAt = Due }, Ready: true, Pending: true);
        foreach (var state in new[]
        {
            pending, pending with { Original = new(null, null) },
            pending with { Original = new(Private + "-card", null) },
            pending with { Original = new(Private + "-card", Due, 2, Due.AddSeconds(-1)) },
            pending with { Original = new(Private + "-card", Due.AddSeconds(30), 2, Due.AddSeconds(1)) },
            pending with { Original = new(Private + "-card", Due.AddSeconds(30), 3) }
        })
        {
            var labels = Labels(Usage(state));
            Assert.Contains(MacText.Text("在 Codex 核对", "check Codex"), labels);
            Assert.DoesNotContain(TimeTextFormatter.FormatTimeWithSeconds(Due), labels);
        }
    }

    [Fact]
    public void StaleOrUnavailableDataBlocksOptInButDoesNotPreventRevocation()
    {
        var locked = Button(Usage(new()), Command.ToggleAutoReset);
        Assert.False(locked.Checked);
        Assert.False(locked.Enabled);
        Assert.Null(locked.AutoReset);

        foreach (var state in new MacResetState[]
        {
            new(Off), new(Off with { CanEnable = false }, Ready: true),
            new(Off with { PreferenceError = true }, Ready: true),
            new(Off, Ready: true, StorageError: true), new(Off, Ready: true, Busy: true),
            new(Off with { IsRunning = true }, Ready: true, Busy: true)
        })
        {
            var disabled = Button(Usage(state), Command.ToggleAutoReset);
            Assert.False(disabled.Enabled);
            Assert.False(disabled.Checked);
            var active = state.Automatic! with { Enabled = true };
            var revoke = Button(Usage(state with { Automatic = active }), Command.ToggleAutoReset);
            Assert.True(revoke.Enabled);
            Assert.True(revoke.Checked);
            Assert.Same(active, revoke.AutoReset);
        }
    }

    [Fact]
    public async Task UpdateHandoffLocksBothPagesAndEitherDirectionOfTheSwitch()
    {
        await using var plugins = new MacPanelPlugins(0, _ => Assert.Fail(), _ => Assert.Fail());
        var modules = PluginSettingsPanel.Build(plugins.Catalog, handingOff: true);
        CheckBounds(modules);
        Assert.All(modules.Parts.OfType<Control>(), item => Assert.False(item.Enabled));
        Assert.All(modules.Parts.OfType<PluginSwitch>(), item => Assert.False(item.Enabled));
        foreach (var state in new[] { On, Off })
        {
            var page = Usage(new(state, Ready: true), handingOff: true);
            Assert.All(page.Parts.OfType<Control>(), item => Assert.False(item.Enabled));
            Assert.Equal(state.Enabled, Button(page, Command.ToggleAutoReset).Checked);
        }
    }

    [Fact]
    public void IdenticalLookingAccountsCannotShareAConsentButton()
    {
        var previous = Usage(new(Off, Ready: true));
        var current = Off with { AccountGeneration = new object() };
        var replacement = Usage(new(current, Ready: true));
        Assert.Equal(Labels(previous), Labels(replacement));
        Assert.False(replacement.CanUpdateInPlace(previous));
        Assert.Same(current, Button(replacement, Command.ToggleAutoReset).AutoReset);
    }

    [Fact]
    public void ScheduleIsSuppressedWhenBusyPausedOrMissingFreshData()
    {
        var scheduled = On with { NextAttemptAt = Due };
        foreach (var state in new MacResetState[]
        {
            new(scheduled), new(scheduled, Ready: true, Busy: true),
            new(scheduled with { IsRunning = true }, Ready: true),
            new(scheduled with { PreferenceError = true }, Ready: true),
            new(scheduled, Ready: true, StorageError: true),
            new(scheduled with { CanEnable = false }, Ready: true)
        })
            Assert.DoesNotContain(TimeTextFormatter.FormatTimeWithSeconds(Due), Labels(Usage(state)));
        Assert.Contains(MacText.Localize("AutoReset_Waiting"), Labels(Usage(new(On, Ready: true))));
        Assert.Contains(MacText.Localize("AutoReset_Running"),
            Labels(Usage(new(On with { IsRunning = true }, Busy: true))));
        Assert.Contains(MacText.Localize("AutoReset_Paused"),
            Labels(Usage(new(Off with { PreferenceError = true }, Ready: true))));
    }

    [Theory]
    [InlineData(RateLimitResetUseStatus.Reset, "已自动使用", "one reset was used", false)]
    [InlineData(RateLimitResetUseStatus.AlreadyRedeemed, "已自动使用", "one reset was used", false)]
    [InlineData(RateLimitResetUseStatus.NothingToReset, "没有可重置", "No eligible usage", false)]
    [InlineData(RateLimitResetUseStatus.NoCredit, "已不可用", "was unavailable", false)]
    [InlineData(RateLimitResetUseStatus.Failed, "未能确认", "unconfirmed", true)]
    [InlineData(RateLimitResetUseStatus.TimedOut, "超时", "timed out", true)]
    [InlineData(RateLimitResetUseStatus.AccountUnverified, "未能核实", "could not be verified", true)]
    public void LastResultUsesLocalizedStatusOnly(RateLimitResetUseStatus result, string zh, string en, bool warning)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            foreach (var language in new[] { "zh-CN", "en-US" })
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
                var recent = On with { LastResult = result };
                var labels = Usage(new(recent, Ready: true)).Parts.OfType<Caption>();
                var message = Assert.Single(labels, item =>
                    item.Value.Contains(language == "zh-CN" ? zh : en, StringComparison.Ordinal));
                Assert.Equal(warning ? LabelStyle.Warning : LabelStyle.Hint, message.Style);
            }
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }
}
