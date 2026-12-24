using System.Globalization;
using System.Runtime.InteropServices;
using StellaTide.Application;
using StellaTide.Application.Updates;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Mac.Views;
using StellaTide.MacCheck.Tests;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Tests;

// AppKit must run on the process main thread. Other invocations of the test
// executable serve the existing synthetic CLI for the provider tests.
internal static class PopoverCheck
{
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern Rect ReadFrame(nint view, nint selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern Pair ReadSize(nint view, nint selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern nint DateAfter(nint cls, nint selector, double seconds);

    public static Task<int> Main(string[] args)
    {
        if (args is ["--activity-cli", var mode]) return Task.FromResult(ActivityCli.Run(mode));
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
        try
        {
            DownloadDestinationCheck.Run();
            BundleSwapCheck.Run();
            var button = Get(item, "button");
            MenuActivityIconCheck.Run(button);
            Send(button, "setTitle:", Str("ST"));
            var panel = new NativePanel(0);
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
                return PanelLayout.Build(quota, reading, false, null, false, sessions: page);
            }
            var first = Activity(0);
            var tick = Activity(1, true);
            list.Move(1);
            var more = Activity(2);
            var pages = new List<PanelLayout> { weekly, settings, weekly, both, badge, updates, progress, advanced,
                first, tick, more };
            var previousCulture = CultureInfo.CurrentUICulture;
            var previousStrings = Strings.Current.Culture;
            try
            {
                foreach (var locale in new[] { "en-US", "zh-CN" })
                {
                    CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(locale);
                    Strings.Current.SetCulture(CultureInfo.CurrentUICulture);
                    pages.Add(ActivitySetupPanel.Build(new(Status: new(ActivityHookSetupState.NotInstalled))));
                    pages.Add(ActivitySetupPanel.Build(new(true, new(ActivityHookSetupState.ApprovalRequired,
                        HasInstalledHandlers: true))));
                    pages.Add(ActivitySetupPanel.Build(new(true, new(ActivityHookSetupState.UpdateRequired,
                        HasInstalledHandlers: true))));
                    pages.Add(ActivitySetupPanel.Build(new(Preview: new(ActivityHookChangeKind.Install,
                        true, string.Concat(Enumerable.Repeat("Example command\n", 24))))));
                    pages.Add(PanelLayout.Build(quota, reading, true, null, false,
                        new UpdateState(UpdateStage.Downloading, release, 37, Reconnecting: true)));
                    foreach (var stage in new[] { UpdateStage.NetworkError, UpdateStage.Downloaded, UpdateStage.Installing, UpdateStage.ManualInstall,
                        UpdateStage.RecoveryRequired, UpdateStage.VerificationFailed })
                        pages.Add(PanelLayout.Build(quota, reading, true, null, false,
                            new UpdateState(stage, release, Issue: InstallIssue.Launch)));
                }
            }
            finally
            {
                CultureInfo.CurrentUICulture = previousCulture;
                Strings.Current.SetCulture(previousStrings);
            }
            pages.Add(weekly);

            Rect Measure()
            {
                Send(Get(Class("NSRunLoop"), "currentRunLoop"), "runUntilDate:",
                    DateAfter(Class("NSDate"), Sel("dateWithTimeIntervalSinceNow:"), 0.1));
                Assert.True(panel.IsVisible);
                return ReadFrame(host, Sel("frame"));
            }

            panel.Display(weekly);
            ShowPopover(panel.Popover, button);
            var initial = Measure();
            Console.WriteLine($"AppKit initial content frame: {initial}");
            Assert.Equal((PanelLayout.Width, weekly.Height), ((int)initial.Width, (int)initial.Height));
            nint downloadPage = 0;
            nint sessionPage = 0;
            foreach (var layout in pages)
            {
                panel.Display(layout);
                var current = Measure();
                Console.WriteLine($"Content frame after redraw: {current}");
                Assert.Equal(new Rect(initial.X, initial.Y, PanelLayout.Width, layout.Height), current);
                var page = Get(Get(host, "subviews"), "lastObject");
                if (layout == progress) downloadPage = page;
                if (layout == advanced) Assert.Equal(downloadPage, page);
                if (layout == first) sessionPage = page;
                if (layout == tick) Assert.Equal(sessionPage, page);
                Assert.Equal(new Rect(0, 0, PanelLayout.Width, layout.Height), ReadFrame(page, Sel("frame")));
                var children = Get(page, "subviews");
                Assert.Equal(layout.Parts.Count, (int)Get(children, "count"));
                for (int i = 0; i < layout.Parts.Count; ++i)
                {
                    var child = Get(children, "objectAtIndex:", i);
                    switch (layout.Parts[i])
                    {
                        case Caption { Style: LabelStyle.Progress } label:
                            Assert.Equal(label.Value, Managed(Get(child, "stringValue")));
                            break;
                        case Caption { Style: LabelStyle.Session } title:
                            Assert.Equal(title.Value, Managed(Get(child, "stringValue")));
                            Assert.Equal(title.Value, Managed(Get(child, "toolTip")));
                            Assert.Equal(4, (int)Get(child, "lineBreakMode"));
                            break;
                        case SessionDot:
                            Assert.NotEqual(0, Get(Get(child, "layer"), "backgroundColor"));
                            break;
                        case Control { Action: Command.NextSessions or Command.PreviousSessions } nav:
                            Assert.Equal((int)nav.Action, (int)Get(child, "tag"));
                            Assert.Equal(nav.Enabled, Flag(child, "isEnabled"));
                            break;
                        case Control { Action: Command.CheckOnLaunch } toggle:
                            Assert.Equal(toggle.Checked == true, Get(child, "state") == 1);
                            Assert.Equal(toggle.Enabled, Flag(child, "isEnabled"));
                            break;
                        case Control { Action: Command.RestartUpdate or Command.ShowInFinder or Command.Download or Command.BrowserDownload
                            or Command.ActivitySettings or Command.ActivityBack or Command.CheckActivity or Command.ToggleActivity
                            or Command.PreviewHooks or Command.PreviewRemoval or Command.ApplyHooks or Command.CancelHooks } action:
                            Assert.Equal(action.Name, Managed(Get(child, "title")));
                            Assert.Equal((int)action.Action, (int)Get(child, "tag"));
                            Assert.Equal(action.Enabled, Flag(child, "isEnabled"));
                            Assert.True(ReadSize(child, Sel("intrinsicContentSize")).X <= action.Bounds.Width,
                                $"Button label does not fit: {action.Name}");
                            break;
                        case Control { Badge: true }:
                            var layers = Get(Get(child, "layer"), "sublayers");
                            var dot = Enumerable.Range(0, (int)Get(layers, "count"))
                                .Select(index => Get(layers, "objectAtIndex:", index))
                                .Single(layer => Managed(Get(layer, "name")) == "StellaTideUpdateDot");
                            Assert.Equal(7, ReadFrame(dot, Sel("frame")).Width);
                            break;
                        case ScrollText notes:
                            var document = Get(child, "documentView");
                            Assert.False(Flag(document, "isEditable"));
                            Assert.Equal(notes.Text, Managed(Get(document, "string")));
                            Assert.True(ReadFrame(document, Sel("frame")).Height > notes.Bounds.Height);
                            break;
                    }
                }
            }
            panel.Display(tick);
            panel.Close();
            panel.Clear();
            Assert.Equal(0, (int)Get(Get(host, "subviews"), "count"));
            panel.Display(weekly);
            ShowPopover(panel.Popover, button);
            Assert.Equal(initial, Measure());
            panel.Close();
        }
        finally
        {
            Send(bar, "removeStatusItem:", item);
            Send(pool, "drain");
        }
        return Task.FromResult(0);
    }
}
