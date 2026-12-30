using System.Globalization;
using System.Runtime.InteropServices;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Application.Updates;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Mac.Views;
using StellaTide.MacCheck.Tests;
using StellaTide.Views.ViewModels;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Tests;

// AppKit must run on the process main thread. Other invocations of the test
// executable serve the existing synthetic CLI for the provider tests.
internal static class PopoverCheck
{
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern nint DateAfter(nint cls, nint selector, double seconds);

    public static Task<int> Main(string[] args)
    {
        if (args is ["--check-reset-lock", var directory]) return Task.FromResult(MacResetFilesTests.ProbeLock(directory));
        if (args is ["--activity-cli", var mode]) return Task.FromResult(ActivityCli.Run(mode));
        if (args is ["--token-cli", var tokenMode]) return Task.FromResult(TokenCli.Run(tokenMode));
        if (args is ["--check-upgrade", var package]) return MacUpgradeCheck.RunAsync(package);
        if (args is ["--check-launch", var appPath]) return MacUpgradeCheck.CheckLaunchAsync(appPath);
        if (args is not ["--check-popover"]) return FakeCli.Main(args);
        if (!OperatingSystem.IsMacOSVersionAtLeast(15) || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new PlatformNotSupportedException("Popover checks require Apple silicon macOS.");

        NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
        var pool = New("NSAutoreleasePool");
        var app = Get(Class("NSApplication"), "sharedApplication");
        Flag(app, "setActivationPolicy:", 1);
        Send(app, "finishLaunching");
        var bar = Get(Class("NSStatusBar"), "systemStatusBar");
        var item = StatusItem(bar);
        var plugins = new MacPanelPlugins(0, _ => { }, _ => Assert.Fail(),
            new MacActivityController(_ => throw new InvalidOperationException("Unexpected session check")));
        try
        {
            DownloadDestinationCheck.Run();
            BundleSwapCheck.Run();
            CheckTokenInput();
            var button = Get(item, "button");
            MenuActivityIconCheck.Run(button);
            Send(button, "setTitle:", Str("ST"));
            // Exercise NSButton's actual checkbox action without touching the user's preferences.
            (int Id, bool Enabled)? clicked = null;
            (GeneralOption Option, int Choice)? selected = null;
            int? analysisSegment = null;
            var credits = new NativeCreditsChecks();
            var targetClass = NativeClass.Create("STTestPanelDelegate", "NSObject", cls =>
            {
                NativeClass.Bind<NativeClass.ActionMethod>(cls, "togglePlugin:", (_, _, sender) =>
                    clicked = ((int)Get(sender, "tag"), Get(sender, "state") == 1), "v@:@");
                NativeClass.Bind<NativeClass.ActionMethod>(cls, "selectGeneral:", (_, _, sender) =>
                    selected = ((GeneralOption)(int)Get(sender, "tag"), (int)Get(Get(sender, "selectedItem"), "tag")), "v@:@");
                NativeClass.Bind<NativeClass.ActionMethod>(cls, "selectAnalysisRange:", (_, _, sender) =>
                    analysisSegment = (int)Get(sender, "selectedSegment"), "v@:@");
                NativeClass.Bind<NativeClass.ActionMethod>(cls, "performAction:", credits.RecordAction, "v@:@");
            });
            var target = Get(Get(targetClass, "new"), "autorelease");
            var panel = new NativePanel(target, button);
            Set(panel.Popover, "setAnimates:", false);
            var host = Get(Get(panel.Popover, "contentViewController"), "view");
            var row = new QuotaRow("Weekly", 75, "Reset", new WeeklyUsage(25, 23));
            var quota = new QuotaPanel("75%", "", "", "Updated", "", [row], MenuMode.Weekly,
                [MenuMode.Weekly, MenuMode.Icon]);
            var reading = new Reading(Refreshing: false);
            var weekly = PanelLayout.Build(quota, reading, false, null, false);
            var settings = PanelLayout.Build(quota, reading, true, null, false);
            var both = PanelLayout.Build(quota with { Rows = [row with { Name = "5-hour", Weekly = null }, row] },
                reading, false, null, false);
            var release = new UpdateRelease(new(0, 3, 0), string.Concat(Enumerable.Repeat("• Example change\n", 12)),
                25 * 1024 * 1024, new string('a', 64), new Uri("https://example.invalid/test.zip"))
            {
                ChineseNotes = string.Concat(Enumerable.Repeat("• 更新示例\n", 12))
            };
            var offer = new UpdateState(UpdateStage.Available, release);
            var badge = PanelLayout.Build(quota, reading, false, null, false, offer);
            var updates = PanelLayout.Build(quota, reading, true, null, false, offer, checkOnLaunch: false);
            var progress = PanelLayout.Build(quota, reading, true, null, false,
                new UpdateState(UpdateStage.Downloading, release, 42));
            var advanced = PanelLayout.Build(quota, reading, true, null, false,
                new UpdateState(UpdateStage.Downloading, release, 57));
            using var list = new MacSessionList(() => { });
            var statuses = new[] { CodexTurnStatus.WaitingForApproval, CodexTurnStatus.WaitingForAnswer,
                CodexTurnStatus.Unknown, CodexTurnStatus.Completed, CodexTurnStatus.Failed,
                CodexTurnStatus.Running, CodexTurnStatus.Running };
            var now = DateTimeOffset.UnixEpoch;
            list.Update(new() { Sessions = statuses.Select((status, index) =>
                new CodexSessionActivity($"test-{index}", "task", status)).ToArray() }, now);
            PanelLayout Activity(int seconds, bool named = false)
            {
                var page = list.Page(now.AddSeconds(seconds), true)!;
                if (named)
                    page.Rows[0] = new(page.Rows[0].Status, page.Rows[0].Details with { Title = new string('A', 180) });
                return PanelLayout.Sessions(_ => page, 600, false);
            }
            var first = Activity(0);
            var tick = Activity(1, true);
            list.Move(1);
            var more = Activity(2);
            var pages = new List<PanelLayout> { weekly, settings, weekly, both, badge, updates, progress, advanced,
                first, tick, more };
            var shortPages = new List<PanelLayout>();
            var previousCulture = CultureInfo.CurrentUICulture;
            var previousStrings = Strings.Current.Culture;
            try
            {
                foreach (var locale in new[] { "en-US", "zh-CN" })
                {
                    MacLocalization.Apply(CultureInfo.GetCultureInfo(locale), Strings.Current.WindowsRegionalCulture);
                    shortPages.AddRange(PanelViewportTests.ShortScreenPages());
                    var sourcePages = SourcePanelTests.BilingualPages();
                    pages.AddRange(sourcePages);
                    shortPages.AddRange(sourcePages.Where(layout => layout.Height > 160));
                    var onlyAgy = SourcePanelTests.BothSources with { Preferences = new(false, true, QuotaSource.Antigravity) };
                    pages.Add(PluginSettingsPanel.Build(plugins.Catalog, false, sources: onlyAgy));
                    shortPages.Add(PluginSettingsPanel.Build(plugins.Catalog, false, sources: SourcePanelTests.BothSources));
                    var analysis = UsageAnalysisPanelTests.Sample(UsageAnalysisRange.Last7Days);
                    pages.Add(PanelLayout.Build(quota with { Rows = null }, reading, false, null, false, analysis: analysis));
                    shortPages.Add(PanelLayout.Build(quota, reading, false, null, false, analysis: analysis,
                        tokens: (TokenHistory.From(null, new(2030, 12, 28)), new())));
                    var agyAnalysis = UsageAnalysisPanelTests.AntigravitySample(UsageAnalysisRange.Today);
                    pages.Add(PanelLayout.Build(quota, reading, false, null, false,
                        sources: onlyAgy with { OverviewEnabled = false }, analysis: agyAnalysis));
                    shortPages.Add(PanelLayout.Build(quota, reading, false, null, false,
                        sources: SourcePanelTests.BothSources, analysis: agyAnalysis,
                        tokens: (TokenHistory.From(null, new(2030, 12, 28), QuotaSource.Antigravity), new())));
                    CheckChannelControls(panel, quota, reading, locale == "zh-CN");
                    CheckAgyPicker();
                    CheckTokenPrompt(replacing: false);
                    CheckTokenPrompt(replacing: true);
                    var allModes = quota with
                    {
                        Options = [MenuMode.FiveHours, MenuMode.Weekly, MenuMode.Lowest, MenuMode.Icon]
                    };
                    foreach (var status in Enum.GetValues<MacLoginStatus>())
                        pages.Add(GeneralSettingsPanel.Build(allModes, new(), new(status), handingOff: false));
                    pages.Add(GeneralSettingsPanel.Build(allModes, new(), new(MacLoginStatus.Enabled), handingOff: true));
                    pages.Add(GeneralSettingsPanel.Build(allModes, new(),
                        new(MacLoginStatus.NotRegistered, MacLoginIssue.ChangeFailed), handingOff: false));
                    pages.Add(GeneralSettingsPanel.Build(allModes, new(), new(MacLoginStatus.RequiresApproval),
                        handingOff: false, settingsUnavailable: true));
                    shortPages.Add(GeneralSettingsPanel.Build(allModes, new(),
                        new(MacLoginStatus.NotRegistered, MacLoginIssue.Translocated), handingOff: false));
                    pages.Add(PanelLayout.Build(quota, reading, true, null, false));
                    var modules = PluginSettingsPanel.Build(plugins.Catalog, handingOff: false);
                    Assert.DoesNotContain(modules.Parts, part => part is Control { Action: Command.ActivitySettings });
                    Assert.Collection(modules.Parts.OfType<PluginSwitch>(),
                        item => Assert.Equal(PluginOption.Overview.Id, item.Id),
                        item => Assert.Equal(PluginOption.CreditsAndLimits.Id, item.Id),
                        item => Assert.Equal(PluginOption.TokenActivity.Id, item.Id),
                        item => Assert.Equal(PluginOption.UsageAnalysis.Id, item.Id));
                    pages.Add(modules);
                    foreach (var option in plugins.Catalog.Options)
                    {
                        plugins.SetEnabled(option.Id, false);
                        pages.Add(PluginSettingsPanel.Build(plugins.Catalog, handingOff: false));
                    }
                    var hidden = QuotaPanel.From(reading, MenuMode.Weekly, plugins.Overview(now));
                    foreach (var option in plugins.Catalog.Options)
                    {
                        plugins.SetEnabled(option.Id, true);
                        pages.Add(PluginSettingsPanel.Build(plugins.Catalog, handingOff: false));
                    }
                    pages.Add(PanelLayout.Build(quota, reading, true, null, false));
                    pages.Add(PanelLayout.Build(hidden, reading, false, null, false));
                    pages.Add(ActivitySetupPanel.Build(new(Status: new(ActivityHookSetupState.NotInstalled))));
                    pages.Add(ActivitySetupPanel.Build(new(true, new(ActivityHookSetupState.ApprovalRequired,
                        HasInstalledHandlers: true))));
                    pages.Add(ActivitySetupPanel.Build(new(true, new(ActivityHookSetupState.UpdateRequired,
                        HasInstalledHandlers: true))));
                    pages.Add(ActivitySetupPanel.Build(new(true, new(ActivityHookSetupState.Active,
                        HasInstalledHandlers: true))));
                    foreach (var issue in new[] { ActivityIssue.Listener, ActivityIssue.Setup, ActivityIssue.Change })
                        pages.Add(ActivitySetupPanel.Build(new(Issue: issue)));
                    shortPages.Add(ActivitySetupPanel.Build(new(Status: new(ActivityHookSetupState.Error, "hookConflict"))));
                    pages.Add(ActivitySetupPanel.Build(new(Preview: new(ActivityHookChangeKind.Install,
                        true, string.Concat(Enumerable.Repeat("Example command\n", 24))))));
                    pages.Add(PanelLayout.Build(quota, reading, true, null, false,
                        new UpdateState(UpdateStage.Downloading, release, 37, Reconnecting: true)));
                    foreach (var stage in new[] { UpdateStage.Current, UpdateStage.NetworkError, UpdateStage.Denied,
                        UpdateStage.InvalidRelease, UpdateStage.VerifyingToken, UpdateStage.RemovingToken })
                        pages.Add(PanelLayout.Build(quota, reading, true, null, false, new UpdateState(stage)));
                    // Both messages can be visible at once. Only synthetic access
                    // metadata is needed to exercise the "previous token kept" suffix.
                    var limited = new UpdateState(UpdateStage.RateLimited)
                    {
                        Access = new(true, UpdateChannel.GitHubPersonal),
                        RetryAt = now,
                        ChannelProblem = new(UpdateQueryFailure.Unverified)
                    };
                    shortPages.Add(PanelLayout.Build(allModes with { TimeFormat = TimeFormatPreference.TwelveHour },
                        reading, true, null, false, limited));
                    shortPages.Add(PanelLayout.Build(quota, reading, true, null, false,
                        new UpdateState(UpdateStage.NetworkError, release)
                        {
                            Access = new(true, UpdateChannel.GitHubPersonal, Fallback: UpdateQueryFailure.Unreadable)
                        }));
                    foreach (var issue in new[] { InstallIssue.Translocated, InstallIssue.Location })
                        pages.Add(PanelLayout.Build(quota, reading, true, null, false,
                            new UpdateState(UpdateStage.Downloaded, release, Issue: issue)));
                    foreach (var issue in new[] { InstallIssue.LaunchTimeout, InstallIssue.Connection,
                        InstallIssue.Identity, InstallIssue.Translocated, InstallIssue.Location })
                        pages.Add(PanelLayout.Build(quota, reading, true, null, false,
                            new UpdateState(UpdateStage.ManualInstall, release, Issue: issue)));
                    foreach (var stage in new[] { UpdateStage.NetworkError, UpdateStage.SaveFailed,
                        UpdateStage.Downloaded, UpdateStage.VerifyingPackage,
                        UpdateStage.Installing, UpdateStage.ManualInstall,
                        UpdateStage.RecoveryRequired, UpdateStage.VerificationFailed })
                        pages.Add(PanelLayout.Build(quota, reading, true, null, false,
                            new UpdateState(stage, release, Issue: InstallIssue.Launch)));
                }
            }
            finally
            {
                Strings.Current.SetCulture(previousStrings);
                CultureInfo.CurrentUICulture = previousCulture;
            }
            pages.Add(weekly);

            Rect Measure()
            {
                Send(Get(Class("NSRunLoop"), "currentRunLoop"), "runUntilDate:",
                    DateAfter(Class("NSDate"), Sel("dateWithTimeIntervalSinceNow:"), 0.1));
                Assert.True(panel.IsVisible);
                return GetRect(host, "frame");
            }

            panel.DisplayFullPage(weekly);
            ShowPopover(panel.Popover, button);
            var initial = Measure();
            Console.WriteLine($"AppKit initial content frame: {initial}");
            Assert.Equal((PanelLayout.Width, weekly.Height), ((int)initial.Width, (int)initial.Height));
            credits.Run(panel, host, quota, reading, Measure);
            CheckTokenActivity(panel, quota, reading, Measure);
            CheckPins(panel, credits.Click, Measure);
            nint downloadPage = 0;
            nint sessionPage = 0;
            var moduleButtons = new Dictionary<int, nint>();
            foreach (var layout in pages)
            {
                if (!layout.Parts.Any(part => part is PluginSwitch)) moduleButtons.Clear();
                var page = panel.DisplayFullPage(layout);
                var current = Measure();
                Console.WriteLine($"Content frame after redraw: {current}");
                Assert.Equal(new Rect(initial.X, initial.Y, PanelLayout.Width, layout.Height), current);
                if (layout == progress) downloadPage = page;
                if (layout == advanced) Assert.Equal(downloadPage, page);
                if (layout == first) sessionPage = page;
                if (layout == tick) Assert.Equal(sessionPage, page);
                Assert.Equal(new Rect(0, 0, PanelLayout.Width, layout.Height), GetRect(page, "frame"));
                var children = Get(page, "subviews");
                Assert.Equal(layout.Parts.Count, (int)Get(children, "count"));
                for (int i = 0; i < layout.Parts.Count; ++i)
                {
                    var child = Get(children, "objectAtIndex:", i);
                    switch (layout.Parts[i])
                    {
                        case AnalysisRangePicker range:
                            Assert.True(Flag(child, "isKindOfClass:", Class("NSSegmentedControl")));
                            Assert.Equal(Sel("selectAnalysisRange:"), Get(child, "action"));
                            Assert.Equal(range.Name, Managed(Get(child, "accessibilityLabel")));
                            Assert.Equal(range.Enabled, Flag(child, "isEnabled"));
                            Assert.Equal(3, (int)Get(child, "segmentCount"));
                            Assert.Equal(range.Selected, (int)Get(child, "selectedSegment"));
                            Assert.InRange(IntrinsicSize(child).X, 1, range.Bounds.Width);
                            foreach (var (segment, label) in new[] { range.Today, range.Week, range.Period }.Index())
                            {
                                Assert.Equal(label, Managed(Get(child, "labelForSegment:", segment)));
                                analysisSegment = null;
                                Send(child, "setSelectedSegment:", segment);
                                Send(Get(child, "target"), "selectAnalysisRange:", child);
                                Assert.Equal(segment, analysisSegment);
                            }
                            Send(child, "setSelectedSegment:", range.Selected);
                            break;
                        case AnalysisHitBar hit:
                            Assert.True(Flag(child, "isKindOfClass:", Class("NSProgressIndicator")));
                            Assert.Equal(!hit.Fraction.HasValue, Flag(child, "isHidden"));
                            break;
                        case PluginSwitch module:
                            Assert.Equal(Sel("togglePlugin:"), Get(child, "action"));
                            Assert.Equal(module.Name, Managed(Get(child, "title")));
                            Assert.Equal(module.Checked, Get(child, "state") == 1);
                            Assert.True(IntrinsicSize(child).X <= module.Bounds.Width);
                            if (!moduleButtons.TryAdd(module.Id, child)) Assert.Equal(moduleButtons[module.Id], child);
                            clicked = null;
                            Send(child, "performClick:", 0);
                            Assert.Equal((module.Id, !module.Checked), clicked);
                            // The next layout must update the checkbox independently of this click.
                            Send(child, "setState:", module.Checked ? 1 : 0);
                            break;
                        case Caption { Style: LabelStyle.Session } title:
                            Assert.Equal(title.Value, Managed(Get(child, "stringValue")));
                            Assert.Equal(title.Value, Managed(Get(child, "toolTip")));
                            Assert.Equal(4, (int)Get(child, "lineBreakMode"));
                            break;
                        case Caption caption:
                            NativeViewportChecks.CheckCaption(child, caption);
                            if (layout.Parts.Any(p => p is AnalysisRangePicker) &&
                                caption.Style is LabelStyle.Note or LabelStyle.Value or LabelStyle.Detail or LabelStyle.DetailValue)
                                Assert.True(IntrinsicSize(child).X <= caption.Bounds.Width,
                                    $"Analysis label does not fit: {caption.Value}");
                            if (i > 0 && layout.Parts[i - 1] is Logo { CenterWithTitle: true })
                            {
                                var logo = GetRect(Get(children, "objectAtIndex:", i - 1), "frame");
                                var titleFrame = GetRect(child, "frame");
                                Assert.Equal(PanelLayout.Width, logo.X + titleFrame.X + titleFrame.Width);
                                Assert.Equal(6, titleFrame.X - logo.X - logo.Width);
                            }
                            break;
                        case SessionDot:
                            Assert.NotEqual(0, Get(Get(child, "layer"), "backgroundColor"));
                            break;
                        case Control { Action: Command.NextSessions or Command.PreviousSessions } nav:
                            Assert.Equal((int)nav.Action, (int)Get(child, "tag"));
                            Assert.Equal(nav.Enabled, Flag(child, "isEnabled"));
                            break;
                        case Control { Checked: not null } toggle:
                            Assert.Equal(toggle.Name, Managed(Get(child, "title")));
                            Assert.Equal((int)toggle.Action, (int)Get(child, "tag"));
                            Assert.Equal(toggle.Checked == true, Get(child, "state") == 1);
                            Assert.Equal(toggle.Enabled, Flag(child, "isEnabled"));
                            Assert.True(IntrinsicSize(child).X <= toggle.Bounds.Width,
                                $"Checkbox label does not fit: {toggle.Name}");
                            break;
                        case ChannelPicker picker:
                            Assert.Equal(picker.Enabled, Flag(child, "isEnabled"));
                            Assert.Equal(picker.Personal ? 1 : 0, (int)Get(child, "indexOfSelectedItem"));
                            break;
                        case GeneralPicker general:
                            Assert.Equal(general, panel.CurrentPart(child));
                            Assert.True(Flag(child, "isKindOfClass:", Class("NSPopUpButton")));
                            Assert.Equal(general.Label, Managed(Get(child, "accessibilityLabel")));
                            Assert.Equal(general.Enabled, Flag(child, "isEnabled"));
                            Assert.Equal(general.Selected, (int)Get(Get(child, "selectedItem"), "tag"));
                            Assert.Equal(general.Choices.Length, (int)Get(child, "numberOfItems"));
                            Assert.Equal(Sel("selectGeneral:"), Get(child, "action"));
                            for (int j = 0; j < general.Choices.Length; j++)
                            {
                                var choice = general.Choices[j];
                                var option = Get(child, "itemAtIndex:", j);
                                Assert.Equal(choice.Value, (int)Get(option, "tag"));
                                Assert.Equal(choice.Enabled, Flag(option, "isEnabled"));
                                if (!choice.Enabled) continue;
                                Assert.True(Flag(child, "selectItemWithTag:", choice.Value));
                                Assert.Equal(choice.Title, Managed(Get(Get(child, "selectedItem"), "title")));
                                var size = IntrinsicSize(child);
                                Assert.True(size.X <= general.Bounds.Width && size.Y <= general.Bounds.Height,
                                    $"{general.Option} choice '{choice.Title}' needs {size} in {general.Bounds}");
                                if (!general.Enabled) continue;
                                selected = null;
                                Send(Get(child, "target"), "selectGeneral:", child);
                                Assert.Equal((general.Option, choice.Value), selected);
                            }
                            Flag(child, "selectItemWithTag:", general.Selected);
                            break;
                        case Control { Symbol: null } action:
                            Assert.Equal(action.Name, Managed(Get(child, "title")));
                            Assert.Equal((int)action.Action, (int)Get(child, "tag"));
                            Assert.Equal(action.Enabled, Flag(child, "isEnabled"));
                            Assert.True(IntrinsicSize(child).X <= action.Bounds.Width,
                                $"Button label does not fit: {action.Name}");
                            if (action.Action == Command.ActivitySettings && (layout == settings || layout == first))
                                credits.Click(child, Command.ActivitySettings);
                            break;
                        case Control { Badge: true }:
                            var layers = Get(Get(child, "layer"), "sublayers");
                            var dot = Enumerable.Range(0, (int)Get(layers, "count"))
                                .Select(index => Get(layers, "objectAtIndex:", index))
                                .Single(layer => Managed(Get(layer, "name")) == "StellaTideUpdateDot");
                            Assert.Equal(7, GetRect(dot, "frame").Width);
                            break;
                        case ScrollText notes:
                            var document = Get(child, "documentView");
                            Assert.False(Flag(document, "isEditable"));
                            Assert.Equal(notes.Text, Managed(Get(document, "string")));
                            Assert.True(GetRect(document, "frame").Height > notes.Bounds.Height);
                            break;
                    }
                }
            }
            NativeViewportChecks.Run(panel, Measure, shortPages);
            panel.DisplayFullPage(tick);
            panel.Close();
            panel.Clear();
            Assert.Equal(0, (int)Get(Get(host, "subviews"), "count"));
            panel.DisplayFullPage(weekly);
            ShowPopover(panel.Popover, button);
            Assert.Equal(initial, Measure());
            panel.Close();
        }
        finally
        {
            plugins.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Send(bar, "removeStatusItem:", item);
            Send(pool, "drain");
        }
        return Task.FromResult(0);
    }

    private static void CheckAgyPicker()
    {
        // Inspect configuration without presenting the picker or opening files.
        var picker = Dialogs.FilePicker(directory: false, agy: true);
        Assert.True(Flag(picker, "treatsFilePackagesAsDirectories"));
        Assert.True(Flag(picker, "showsHiddenFiles"));
        Assert.True(Flag(picker, "canChooseFiles"));
        Assert.False(Flag(picker, "canChooseDirectories"));
        Assert.False(Flag(picker, "allowsMultipleSelection"));
        Assert.Contains("⇧⌘G", Managed(Get(picker, "message")));
        const string path = "/Applications/Example.app/Contents/Resources/agy";
        var prompt = Dialogs.AgyPrompt(path);
        Assert.EndsWith(path, Managed(Get(prompt, "informativeText")));
        var buttons = Get(prompt, "buttons");
        Assert.Equal("\r", Managed(Get(Get(buttons, "firstObject"), "keyEquivalent")));
        Assert.Equal("", Managed(Get(Get(buttons, "lastObject"), "keyEquivalent")));
        Assert.False(Flag(Dialogs.FilePicker(directory: false), "treatsFilePackagesAsDirectories"));
    }

    private static void CheckPins(NativePanel panel, Action<nint, Command> click, Func<Rect> measure)
    {
        var state = SourcePanelTests.BothSources;
        var layout = SourcePanelTests.Home(state);
        var page = panel.DisplayFullPage(layout, Command.Settings);
        Assert.Equal(layout.Height, measure().Height);
        nint Button(Control control) => Get(Get(page, "subviews"), "objectAtIndex:", layout.Parts.IndexOf(control));
        var sessions = Button(PanelLayoutChecks.Button(layout, Command.Sessions));
        Assert.NotEqual(0, Get(sessions, "image"));
        click(sessions, Command.Sessions);

        var control = PanelLayoutChecks.Button(layout, Command.PinGeminiFiveHour);
        var pin = Button(control);
        Assert.NotEqual(0, Get(pin, "image"));
        Assert.Equal(control.Name, Managed(Get(pin, "accessibilityLabel")));
        var areas = Get(page, "trackingAreas");
        var area = Enumerable.Range(0, (int)Get(areas, "count"))
            .Select(index => Get(areas, "objectAtIndex:", index)).Single(item => Get(item, "owner") == pin);
        var row = control.PinArea!.Value;
        Assert.Equal(row with { Y = layout.Height - row.Y - row.Height }, GetRect(area, "rect"));

        // Drive the tracking callbacks directly. The real pointer can be
        // anywhere on a desktop running the synthetic fixture.
        var window = Get(pin, "window");
        Flag(window, "makeFirstResponder:", 0);
        Send(pin, "mouseExited:", 0);
        Assert.Equal(0, (int)Get(pin, "imagePosition"));
        Send(pin, "mouseEntered:", 0);
        Assert.Equal(1, (int)Get(pin, "imagePosition"));
        click(pin, control.Action);
        var pinned = SourcePanelTests.Home(state with { Preferences = state.Preferences.Pin(QuotaSource.Antigravity) });
        Assert.Equal(page, panel.DisplayFullPage(pinned));
        Assert.Equal(pin, Button(control));
        Assert.Equal(PanelLayoutChecks.Button(pinned, control.Action).Name, Managed(Get(pin, "accessibilityLabel")));
        Assert.Equal(1, (int)Get(pin, "imagePosition"));
        if (Flag(pin, "acceptsFirstResponder"))
        {
            panel.DisplayFullPage(pinned, control.Action);
            Send(pin, "mouseExited:", 0);
            Assert.Equal(pin, Get(window, "firstResponder"));
            Assert.Equal(1, (int)Get(pin, "imagePosition"));
        }
        var more = SourcePanelTests.Home(state, activity: SourcePanelTests.ManySessions);
        var dots = Get(sessions, "image");
        Assert.Equal(page, panel.DisplayFullPage(more));
        Assert.NotEqual(dots, Get(sessions, "image"));
        Assert.Contains("26", Managed(Get(sessions, "accessibilityLabel")));
        var current = PanelLayoutChecks.Button(more, Command.Sessions);
        var renamed = more with { Parts = [.. more.Parts] };
        var description = current.Name + " · Running";
        renamed.Parts[more.Parts.IndexOf(current)] = current with { Name = description };
        var image = Get(sessions, "image");
        Assert.Equal(page, panel.DisplayFullPage(renamed));
        Assert.Equal(image, Get(sessions, "image"));
        Assert.Equal(description, Managed(Get(sessions, "toolTip")));
        Assert.Equal(description, Managed(Get(sessions, "accessibilityLabel")));
        if (Flag(pin, "acceptsFirstResponder")) Assert.Equal(pin, Get(window, "firstResponder"));
        click(sessions, Command.Sessions);
        Flag(window, "makeFirstResponder:", 0);
        Send(pin, "mouseExited:", 0);
        Assert.Equal(0, (int)Get(pin, "imagePosition"));
    }

    private static void CheckTokenActivity(NativePanel panel, QuotaPanel quota, Reading reading,
        Func<Rect> measure)
    {
        var previous = Strings.Current.Culture;
        var today = new DateOnly(2027, 1, 3);
        var summary = new TokenActivitySummary(long.MaxValue, 987654, 8280, 8, 21,
            [new(today.AddDays(-27), long.MaxValue), new(today.AddDays(-2), 0), new(today, 12345)]);
        try
        {
            foreach (var language in new[] { "en-US", "zh-CN" })
            {
                MacLocalization.Apply(CultureInfo.GetCultureInfo(language), Strings.Current.WindowsRegionalCulture);
                var selection = new TokenSelection();
                var localSelection = new TokenSelection { Summary = true };
                nint Display(QuotaPanel view, TokenHistory history, bool refreshing = false)
                {
                    bool viewingLocal = history.Source == QuotaSource.Antigravity;
                    var layout = PanelLayout.Build(view, reading with { Refreshing = refreshing },
                        false, null, false, tokens: (history, viewingLocal ? localSelection : selection),
                        sources: viewingLocal ? SourcePanelTests.BothSources with { OverviewEnabled = false } : null);
                    var page = panel.DisplayFullPage(layout);
                    Assert.Equal(layout.Height, (int)measure().Height);
                    int button = layout.Parts.FindIndex(part => part is Control { Action: Command.Refresh });
                    Assert.Equal(!refreshing, Flag(Get(Get(page, "subviews"), "objectAtIndex:", button), "isEnabled"));
                    int index = layout.Parts.FindIndex(part => part is TokenPanel);
                    return Get(Get(page, "subviews"), "objectAtIndex:", index);
                }
                var original = TokenHistory.From(summary, today);
                var child = Display(quota, original);
                NativeTokenPanelChecks.Check(child, original, selection);
                selection.Select(original, 14);
                Assert.Equal(child, Display(quota, original, refreshing: true));
                var tick = quota with { Rows = [quota.Rows![0] with { Weekly = new WeeklyUsage(25, 23.01) }] };
                var updated = TokenHistory.From(summary with { LifetimeTokens = 76 }, today);
                Assert.Equal(child, Display(tick, updated));
                Assert.Equal(14, selection.Index(updated));
                var nextDay = TokenHistory.From(null, today.AddDays(1));
                Assert.Equal(child, Display(tick, nextDay));
                Assert.Equal(13, selection.Index(nextDay));
                NativeTokenPanelChecks.Check(child, nextDay, selection);
                var empty = TokenHistory.From(null, today, QuotaSource.Antigravity);
                localSelection.Select(empty, 6);
                var localChild = Display(quota, empty);
                NativeTokenPanelChecks.Check(localChild, empty, localSelection);
                var local = TokenHistory.From(TokenActivitySummary.LocalWindow([new(today, long.MaxValue)], today),
                    today, QuotaSource.Antigravity);
                Assert.Equal(localChild, Display(quota, local));
                NativeTokenPanelChecks.Check(localChild, local, localSelection);
                Assert.True(localSelection.Summary);
                Assert.Equal(6, localSelection.Index(local));
                Assert.False(selection.Summary);
                Assert.Equal(13, selection.Index(nextDay));
                NativeTokenPanelChecks.Check(Display(tick, nextDay), nextDay, selection);
                panel.DisplayFullPage(PanelLayout.Build(quota, reading, false, null, false));
            }
        }
        finally { Strings.Current.SetCulture(previous); }
    }

    private static void CheckTokenInput()
    {
        Assert.Empty(Dialogs.GitHubTokenCandidate(Str("")));
        Assert.Equal(4096, Dialogs.GitHubTokenCandidate(Str(new string('x', 4096))).Length);
        Assert.Empty(Dialogs.GitHubTokenCandidate(Str(new string('x', 4097))));
        // Str uses a C string and would discard the suffix before reaching the test.
        const string pasted = "ghp_fixture\0suffix";
        var chars = Marshal.StringToHGlobalUni(pasted);
        try
        {
            var value = Get(Class("NSString"), "stringWithCharacters:length:", chars, pasted.Length);
            Assert.Equal(pasted.Length, (int)Get(value, "length"));
            Assert.Empty(Dialogs.GitHubTokenCandidate(value));
        }
        finally
        {
            Marshal.FreeHGlobal(chars);
        }
    }

    private static void CheckChannelControls(NativePanel panel, QuotaPanel quota, Reading reading, bool chinese)
    {
        foreach (var access in new[] { new UpdateAccess(false, UpdateChannel.GitHubAnonymous),
            new UpdateAccess(true, UpdateChannel.GitHubAnonymous),
            new UpdateAccess(true, UpdateChannel.GitHubPersonal, Fallback: UpdateQueryFailure.InvalidToken) })
        {
            var state = new UpdateState { Access = access };
            var layout = PanelLayout.Build(quota, reading, true, null, false, state);
            var picker = Assert.Single(layout.Parts.OfType<ChannelPicker>());
            bool personal = access.Preferred == UpdateChannel.GitHubPersonal;
            var preferred = personal ? ChannelAction.Personal : ChannelAction.Anonymous;
            var page = panel.DisplayFullPage(layout);
            var button = Get(Get(page, "subviews"), "objectAtIndex:", layout.Parts.IndexOf(picker));
            Assert.True(Flag(button, "isKindOfClass:", Class("NSPopUpButton")));
            Assert.Equal(Sel("selectChannel:"), Get(button, "action"));
            Assert.Equal(chinese ? "更新渠道" : "Update channel", Managed(Get(button, "accessibilityLabel")));
            var size = IntrinsicSize(button);
            Assert.True(size.X <= picker.Bounds.Width && size.Y <= picker.Bounds.Height,
                $"Channel picker does not fit: {size} in {picker.Bounds}");
            Assert.Equal(access.HasToken ? 5 : 2, (int)Get(button, "numberOfItems"));
            Assert.Equal(preferred, (ChannelAction)(int)Get(Get(button, "selectedItem"), "tag"));

            void CheckItem(int position, ChannelAction action, string title)
            {
                var item = Get(button, "itemAtIndex:", position);
                Assert.Equal(action, (ChannelAction)(int)Get(item, "tag"));
                Assert.Equal(title, Managed(Get(item, "title")));
                Send(button, "selectItemAtIndex:", position);
                Assert.Equal(action, NativePanel.ReadChannelAction(button, personal));
                Assert.Equal(preferred, (ChannelAction)(int)Get(Get(button, "selectedItem"), "tag"));
            }

            CheckItem(0, ChannelAction.Anonymous, chinese ? "GitHub 匿名" : "GitHub (anonymous)");
            CheckItem(1, ChannelAction.Personal, chinese ? "GitHub 个人" : "GitHub (personal)");
            if (access.HasToken)
            {
                Assert.True(Flag(Get(button, "itemAtIndex:", 2), "isSeparatorItem"));
                CheckItem(3, ChannelAction.Replace, chinese ? "更换令牌…" : "Replace token…");
                CheckItem(4, ChannelAction.Remove, chinese ? "移除令牌…" : "Remove token…");
            }
        }
    }

    // Inspect the prompt without showing a modal, dispatching Paste or accessing the keychain.
    private static void CheckTokenPrompt(bool replacing)
    {
        var (alert, menu) = Dialogs.GitHubTokenPrompt(replacing);
        var field = Get(alert, "accessoryView");
        Assert.True(Flag(field, "isKindOfClass:", Class("NSSecureTextField")));
        Assert.True(Flag(Get(field, "cell"), "echosBullets"));
        Assert.True(Flag(field, "isEditable"));
        Assert.Equal("", Managed(Get(field, "stringValue")));
        Assert.Equal(field, Get(Get(alert, "window"), "initialFirstResponder"));
        Send(field, "setStringValue:", Str("ghp_fixture"));
        Assert.Equal("ghp_fixture", Dialogs.GitHubTokenCandidate(Get(field, "stringValue")));
        Send(field, "setStringValue:", Str(""));
        Assert.Equal(Strings.Get(replacing ? "Update_ReplaceTokenTitle" : "Update_TokenName"),
            Managed(Get(alert, "messageText")));
        var buttons = Get(alert, "buttons");
        Assert.Equal("\r", Managed(Get(Get(buttons, "firstObject"), "keyEquivalent")));
        Assert.Equal("\u001b", Managed(Get(Get(buttons, "lastObject"), "keyEquivalent")));
        var edit = Get(Get(menu, "itemAtIndex:", 0), "submenu");
        var paste = Get(edit, "itemAtIndex:", 0);
        Assert.Equal(Sel("paste:"), Get(paste, "action"));
        Assert.Equal(0, Get(paste, "target"));
        Assert.Equal("v", Managed(Get(paste, "keyEquivalent")));
        Assert.Equal(1 << 20, (int)Get(paste, "keyEquivalentModifierMask")); // NSEventModifierFlagCommand
    }
}
