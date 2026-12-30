using System.Globalization;
using StellaTide.Application.Updates;
using StellaTide.Mac.Views;
using static StellaTide.Mac.Tests.PanelLayoutChecks;
using Page = StellaTide.Mac.MenuApplication.Page;

namespace StellaTide.Mac.Tests;

public sealed class UpdatePanelTests
{
    private static readonly UpdateRelease Offer = new(new(2, 0, 1), "• First change\n• Second change",
        30_000_000, new string('a', 64), new Uri("https://example.invalid/mac.zip"))
    {
        ChineseNotes = "• 第一项改进\n• 第二项改进"
    };

    private static PanelLayout Build(UpdateState state, bool settings = true, bool startup = true)
    {
        var panel = new QuotaPanel("50%", "", "Pro", "Updated", "", [], MenuMode.Weekly,
            [MenuMode.FiveHours, MenuMode.Weekly, MenuMode.Lowest, MenuMode.Icon]);
        return PanelLayout.Build(panel, new(Refreshing: false), settings, null, false, state, startup);
    }

    [Fact]
    public void OnlyEnabledUpdateButtonsDispatchTheirOwnAction()
    {
        foreach (var stage in Enum.GetValues<UpdateStage>())
        foreach (var release in new[] { Offer, null })
        {
            var section = PanelLayout.SoftwareUpdate([], 0, new(stage, release), true, default);
            foreach (var button in section.Parts.OfType<Control>())
            {
                Assert.Equal(button.Enabled, MenuApplication.UpdateHandler(button, button.Action) != null);
                Assert.Null(MenuApplication.UpdateHandler(null, button.Action));
            }
        }

        var ready = Button(Build(new(UpdateStage.Downloaded, Offer)), Command.RestartUpdate);
        Assert.Null(MenuApplication.UpdateHandler(ready, Command.CheckUpdates));
        var done = Button(Build(new()), Command.Settings);
        Assert.Null(MenuApplication.UpdateHandler(done, done.Action));
    }

    [Fact]
    public void ChannelCommandsSelectOrPromptOnlyWhenThePickerIsAvailable()
    {
        foreach (var stage in Enum.GetValues<UpdateStage>())
        foreach (bool saved in new[] { false, true })
        {
            var state = new UpdateState(stage) { Access = new(saved, UpdateChannel.GitHubAnonymous) };
            var picker = Assert.Single(Build(state).Parts.OfType<ChannelPicker>());
            void Check(ChannelAction action, UpdateChannel? channel = null, ChannelAction? dialog = null) =>
                Assert.Equal(picker.Enabled ? (channel, dialog) : default, MenuApplication.ChannelSelection(state, action));

            Check(ChannelAction.Anonymous, UpdateChannel.GitHubAnonymous);
            if (saved) Check(ChannelAction.Personal, UpdateChannel.GitHubPersonal);
            else Check(ChannelAction.Personal, dialog: ChannelAction.Personal);
            Check(ChannelAction.Replace, dialog: saved ? ChannelAction.Replace : null);
            Check(ChannelAction.Remove, dialog: saved ? ChannelAction.Remove : null);
            Check((ChannelAction)0);
        }
    }

    [Fact]
    public void SettingsAndDoneKeepTheirReturnTargetsDuringUpdates()
    {
        foreach (var stage in Enum.GetValues<UpdateStage>())
        {
            var state = new UpdateState(stage, Offer);
            Assert.True(Button(Build(state, settings: false), Command.Settings).Enabled);
            Assert.True(Button(Build(state), Command.Settings).Enabled);
        }
        Assert.Equal((Page.Settings, (Command?)null), MenuApplication.SettingsNavigation(Page.Home, Page.Home, Page.Home));
        Assert.Equal((Page.Home, (Command?)null), MenuApplication.SettingsNavigation(Page.Settings, Page.Settings, Page.Settings));
        Assert.Equal((Page.Home, (Command?)Command.GeneralSettings),
            MenuApplication.SettingsNavigation(Page.General, Page.Home, Page.Settings));
        Assert.Equal((Page.Home, (Command?)Command.PluginSettings),
            MenuApplication.SettingsNavigation(Page.Plugins, Page.Settings, Page.Home));
        Assert.Equal((Page.Settings, (Command?)Command.PluginSettings),
            MenuApplication.SettingsNavigation(Page.Usage, Page.Home, Page.Home));
    }

    [Theory]
    [InlineData("zh-CN", "启动时检查", "钥匙串", "匿名", "已保留原令牌")]
    [InlineData("en-US", "Check at launch", "Keychain", "anonymous", "Previous token kept")]
    public void ChannelMessagesDistinguishThePreferenceFromTheLastCheck(
        string language, string startup, string keychain, string anonymous, string kept)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            var current = new UpdateState(UpdateStage.Current)
            {
                Access = new(true, UpdateChannel.GitHubPersonal, Verified: true),
                Quota = new(4980, 5000)
            };
            var settings = Build(current);
            Assert.Equal(startup, Button(settings, Command.CheckOnLaunch).Name);
            Assert.Contains(settings.Parts.OfType<Caption>(), c => c.Value.Contains("4980 / 5000", StringComparison.Ordinal));
            var main = Build(current, settings: false);
            Assert.Empty(main.Parts.OfType<ChannelPicker>());
            Assert.False(Button(main, Command.Settings).Badge);
            foreach (var failure in new[] { UpdateQueryFailure.Unreadable, UpdateQueryFailure.InvalidToken, UpdateQueryFailure.Unverified })
            {
                var fallback = Build(new(UpdateStage.Current)
                {
                    Access = new(true, UpdateChannel.GitHubPersonal, Fallback: failure)
                });
                var picker = Assert.Single(fallback.Parts.OfType<ChannelPicker>());
                Assert.True(picker.Personal && picker.HasToken && picker.Enabled);
                var message = Assert.Single(fallback.Parts.OfType<Caption>(), c => c.Style == LabelStyle.Warning);
                Assert.Contains(anonymous, message.Value, StringComparison.Ordinal);
                Assert.Equal(failure == UpdateQueryFailure.Unreadable, message.Value.Contains(keychain, StringComparison.Ordinal));
            }
            var failed = Build(current with { ChannelProblem = new(UpdateQueryFailure.InvalidToken) });
            Assert.Contains(failed.Parts.OfType<Caption>(), c => c.Value.Contains(kept, StringComparison.Ordinal));
            var retained = Build(new() { Access = new(true, UpdateChannel.GitHubAnonymous) });
            var selection = Assert.Single(retained.Parts.OfType<ChannelPicker>());
            Assert.True(selection.HasToken && !selection.Personal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void EditingAndVerificationCannotDisruptTransfersOrInstallation()
    {
        foreach (var stage in Enum.GetValues<UpdateStage>())
        {
            var layout = Build(new(stage, Offer));
            var disabled = stage is UpdateStage.Checking or UpdateStage.VerifyingToken or UpdateStage.RemovingToken
                or UpdateStage.Downloading or UpdateStage.Downloaded or UpdateStage.Installing or UpdateStage.Installed
                or UpdateStage.VerifyingPackage or UpdateStage.ManualInstall or UpdateStage.RecoveryRequired;
            Assert.Equal(!disabled, Assert.Single(layout.Parts.OfType<ChannelPicker>()).Enabled);
            if (stage is UpdateStage.VerifyingToken or UpdateStage.RemovingToken)
            {
                Assert.False(Button(layout, Command.CheckUpdates).Enabled);
                Assert.DoesNotContain(layout.Parts.OfType<Control>(), b => b.Action == Command.Download);
            }
        }
    }

    [Theory]
    [InlineData("zh-CN", "软件更新", "检查更新", "下载 ZIP")]
    [InlineData("en-US", "Software update", "Check now", "Download ZIP")]
    public void GearOpensLocalizedNotesInSettingsOnly(string language, string title, string check, string download)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            var update = new UpdateState(UpdateStage.Available, Offer);
            var main = Build(update, settings: false);
            Assert.True(Button(main, Command.Settings).Badge);
            Assert.False(Button(Build(new(), settings: false), Command.Settings).Badge);
            Assert.Empty(main.Parts.OfType<ScrollText>());
            Assert.DoesNotContain(main.Parts.OfType<Control>(), b => b.Action == Command.Download);
            var settings = Build(update, startup: false);
            var appVersion = typeof(MenuApplication).Assembly.GetName().Version!.ToString(3);
            Assert.Contains(settings.Parts.OfType<Caption>(), c => c.Value == $"{title} · {appVersion}");
            var label = language == "zh-CN" ? "新版" : "Version";
            Assert.Contains(settings.Parts.OfType<Caption>(), c =>
                c.Value.StartsWith($"{label} {Offer.Version} ·", StringComparison.Ordinal));
            Assert.Equal(check, Button(settings, Command.CheckUpdates).Name);
            Assert.True(Button(settings, Command.CheckUpdates).Enabled);
            Assert.False(Button(settings, Command.CheckOnLaunch).Checked);
            Assert.Equal(download, Button(settings, Command.Download).Name);
            Assert.Equal(language == "zh-CN" ? Offer.ChineseNotes : Offer.EnglishNotes,
                Assert.Single(settings.Parts.OfType<ScrollText>()).Text);
            var missing = language == "zh-CN" ? Offer with { ChineseNotes = "" } : Offer with { EnglishNotes = "" };
            var withoutNotes = Build(update with { Release = missing });
            Assert.Empty(withoutNotes.Parts.OfType<ScrollText>());
            Assert.True(Button(withoutNotes, Command.Download).Enabled);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void WaitingForTheFirstBytesLooksDifferentFromAnActiveSlowTransfer()
    {
        var waiting = Build(new(UpdateStage.Downloading, Offer));
        var started = Build(new(UpdateStage.Downloading, Offer, 0));
        Assert.True(started.CanUpdateInPlace(waiting));
        Assert.Contains("<1%", Assert.Single(started.Parts.OfType<Caption>(), c => c.Style == LabelStyle.Progress).Value);
        Assert.DoesNotContain('%', Assert.Single(waiting.Parts.OfType<Caption>(), c => c.Style == LabelStyle.Progress).Value);
        Assert.True(Button(waiting, Command.CancelDownload).Enabled);
    }

    [Theory]
    [InlineData("zh-CN", "用浏览器下载", "重试下载", "正在重连")]
    [InlineData("en-US", "Use browser", "Retry download", "Reconnecting")]
    public void BrowserDownloadIsOnlyOfferedForANetworkFailureWithAVerifiedSource(
        string language, string browser, string retry, string reconnecting)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            var active = Build(new(UpdateStage.Downloading, Offer, 30));
            var reconnect = Build(new(UpdateStage.Downloading, Offer, 30, Reconnecting: true));
            Assert.True(reconnect.CanUpdateInPlace(active));
            var progress = Assert.Single(reconnect.Parts.OfType<Caption>(), c => c.Style == LabelStyle.Progress);
            Assert.Contains(reconnecting, progress.Value);
            Assert.Contains("30%", progress.Value);
            Assert.True(Button(reconnect, Command.CancelDownload).Enabled);
            var failed = Build(new(UpdateStage.NetworkError, Offer));
            Assert.Equal(browser, Button(failed, Command.BrowserDownload).Name);
            Assert.Equal(retry, Button(failed, Command.Download).Name);
            Assert.True(Button(failed, Command.CheckUpdates).Enabled);
            Assert.Contains(failed.Parts.OfType<Caption>(), c => c.Style == LabelStyle.Warning &&
                c.Value.Contains(Offer.Version.ToString(), StringComparison.Ordinal));
            foreach (var stage in Enum.GetValues<UpdateStage>())
            {
                var state = new UpdateState(stage, stage == UpdateStage.NetworkError ? null : Offer);
                Assert.DoesNotContain(Build(state).Parts.OfType<Control>(), c => c.Action == Command.BrowserDownload);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void ManualChecksAndCancelStaySeparateFromQuotaAndFromStartupPreference()
    {
        var idle = Build(new());
        Assert.True(Button(idle, Command.CheckOnLaunch).Checked);
        Assert.False(Button(Build(new(UpdateStage.Checking)), Command.CheckUpdates).Enabled);
        var current = Build(new(UpdateStage.Current), startup: false);
        Assert.DoesNotContain(current.Parts.OfType<Control>(), b => b.Action == Command.Download);
        Assert.True(Button(current, Command.CheckUpdates).Enabled);
        var busy = Build(new(UpdateStage.Downloading, Offer, 41));
        Assert.True(Button(busy, Command.CancelDownload).Enabled);
        Assert.False(Button(busy, Command.CheckUpdates).Enabled);
        Assert.Contains(busy.Parts.OfType<Caption>(), c => c.Value.Contains("41%", StringComparison.Ordinal));
        var next = Build(new(UpdateStage.Downloading, Offer, 52));
        Assert.True(next.CanUpdateInPlace(busy));
        Assert.Contains("52%", Assert.Single(next.Parts.OfType<Caption>(), c => c.Style == LabelStyle.Progress).Value);
        Assert.Single(next.Parts.OfType<ScrollText>());
        Assert.False(next.CanUpdateInPlace(Build(new(UpdateStage.Available, Offer))));
        Assert.False(next.CanUpdateInPlace(Build(new(UpdateStage.Downloading, Offer, 51), startup: false)));
        var done = Build(new(UpdateStage.Downloaded, Offer));
        Assert.False(done.CanUpdateInPlace(next));
        Assert.DoesNotContain(done.Parts.OfType<Control>(), b => b.Action is Command.CancelDownload or Command.Download);
        Assert.Contains(done.Parts.OfType<Caption>(), c => c.Style == LabelStyle.Hint && c.Value.Contains("ZIP", StringComparison.Ordinal));
    }

    [Fact]
    public void OnlySettingsNavigationRemainsAvailableDuringTheHandoff()
    {
        foreach (var stage in new[] { UpdateStage.Installing, UpdateStage.Installed })
        {
            var state = new UpdateState(stage, Offer);
            foreach (var layout in new[] { Build(state), Build(state, settings: false) })
            {
                Assert.Equal(Command.Settings, Assert.Single(layout.Parts.OfType<Control>(), c => c.Enabled).Action);
                Assert.DoesNotContain(layout.Parts.OfType<Control>(), c => c.Action == Command.ShowInFinder);
            }
            Assert.False(Button(Build(state), Command.RestartUpdate).Enabled);
            foreach (var index in new[] { 0, 1 })
                Assert.All(PanelLayout.Sessions(_ => new(7, index, 2, []), 600, state.HandingOff)
                    .Parts.OfType<Control>(), c => Assert.False(c.Enabled));
        }
    }

    [Theory]
    [InlineData("zh-CN", "重启并更新", "在访达中显示", "已恢复原版", "备份目录")]
    [InlineData("en-US", "Restart & Update", "Show in Finder", "previous version is back", "backup folder")]
    public void RestartIsExplicitAndFinderIsOnlyForRecoverableFailures(string language, string restart,
        string finder, string restored, string backup)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            static Control[] Actions(PanelLayout layout) => layout.Parts.OfType<Control>()
                .Where(c => c.Action is Command.CheckUpdates or Command.Download or Command.CancelDownload
                    or Command.RestartUpdate or Command.ShowInFinder).ToArray();

            var ready = Assert.Single(Actions(Build(new(UpdateStage.Downloaded, Offer))));
            Assert.Equal((Command.RestartUpdate, restart, true), (ready.Action, ready.Name, ready.Enabled));
            foreach (var issue in new[] { InstallIssue.Location, InstallIssue.Preparation, InstallIssue.Launch })
            {
                var manual = Build(new(UpdateStage.ManualInstall, Offer, Issue: issue));
                var action = Assert.Single(Actions(manual));
                Assert.Equal((Command.ShowInFinder, finder, true), (action.Action, action.Name, action.Enabled));
                var warning = Assert.Single(manual.Parts.OfType<Caption>(), c => c.Style == LabelStyle.Warning);
                Assert.Equal(issue == InstallIssue.Launch, warning.Value.Contains(restored, StringComparison.Ordinal));
            }
            var recovery = Build(new(UpdateStage.RecoveryRequired, Offer, Issue: InstallIssue.Launch));
            Assert.Equal(Command.ShowInFinder, Assert.Single(Actions(recovery)).Action);
            Assert.Contains(recovery.Parts.OfType<Caption>(), c => c.Value.Contains(backup, StringComparison.Ordinal));
            Assert.Equal([Command.CheckUpdates, Command.Download],
                Actions(Build(new(UpdateStage.VerificationFailed, Offer))).Select(c => c.Action));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void AllStatesFitAndKeepControlsSeparateEvenWithLongReleaseNotes()
    {
        var longNotes = new string('x', 4096);
        var release = Offer with { ChineseNotes = longNotes, EnglishNotes = longNotes };
        foreach (var stage in Enum.GetValues<UpdateStage>())
        foreach (var access in new UpdateAccess[] { new(false, UpdateChannel.GitHubAnonymous),
                     new(true, UpdateChannel.GitHubPersonal, Fallback: UpdateQueryFailure.Unreadable) })
        {
            bool hasOffer = stage is UpdateStage.Available or UpdateStage.Downloading or UpdateStage.Downloaded or
                UpdateStage.VerificationFailed or UpdateStage.SaveFailed or UpdateStage.NetworkError or
                UpdateStage.Installing or UpdateStage.Installed or UpdateStage.ManualInstall or UpdateStage.RecoveryRequired;
            var layout = Build(new(stage, hasOffer ? release : null) { Access = access });
            Assert.InRange(layout.Height, 300, 600);
            if (hasOffer) Assert.True(Assert.Single(layout.Parts.OfType<ScrollText>()).Bounds.Height >= 40);
            CheckBounds(layout);
        }
    }

    [Theory]
    [InlineData("zh-CN", "隔离", "校验", "已恢复")]
    [InlineData("en-US", "isolated", "Verify", "restored")]
    public void FinderPreflightAndHandoffFailuresAreActionable(string language, string isolated,
        string verify, string restored)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            foreach (var issue in new[] { InstallIssue.Translocated, InstallIssue.Location })
            {
                var ready = Build(new(UpdateStage.Downloaded, Offer, Issue: issue));
                Assert.Contains(verify, Button(ready, Command.ShowInFinder).Name);
                Assert.DoesNotContain(ready.Parts.OfType<Control>(), b => b.Action == Command.RestartUpdate);
                var reason = Assert.Single(ready.Parts.OfType<Caption>(), c => c.Style == LabelStyle.Warning);
                Assert.Equal(issue == InstallIssue.Translocated, reason.Value.Contains(isolated, StringComparison.Ordinal));
                CheckBounds(ready);
            }
            var warnings = new HashSet<string>();
            foreach (var issue in new[] { InstallIssue.LaunchTimeout, InstallIssue.Connection, InstallIssue.Identity })
            {
                var failed = Build(new(UpdateStage.ManualInstall, Offer, Issue: issue));
                var reason = Assert.Single(failed.Parts.OfType<Caption>(), c => c.Style == LabelStyle.Warning);
                Assert.Contains(restored, reason.Value);
                Assert.True(warnings.Add(reason.Value));
                Assert.True(Button(failed, Command.ShowInFinder).Enabled);
                CheckBounds(failed);
            }
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }
}
