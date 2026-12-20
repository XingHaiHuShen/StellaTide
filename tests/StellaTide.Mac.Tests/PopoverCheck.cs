using System.Runtime.InteropServices;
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
    private static extern nint DateAfter(nint cls, nint selector, double seconds);

    public static Task<int> Main(string[] args)
    {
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
            var button = Get(item, "button");
            Send(button, "setTitle:", Str("ST"));
            var panel = new NativePanel(0);
            Set(panel.Popover, "setAnimates:", false);
            var host = Get(Get(panel.Popover, "contentViewController"), "view");
            var row = new QuotaRow("Weekly", 75, "Reset", 77);
            var quota = new QuotaPanel("75%", "", "", "Updated", "", [row], MenuMode.Weekly,
                [MenuMode.Weekly, MenuMode.Icon]);
            var reading = new Reading(Refreshing: false);
            var weekly = PanelLayout.Build(quota, reading, false, null, false);
            var settings = PanelLayout.Build(quota, reading, true, null, false);
            var both = PanelLayout.Build(quota with { Rows = [row with { Name = "5-hour" }, row] },
                reading, false, null, false);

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
            foreach (var layout in new[] { weekly, settings, weekly, both, weekly })
            {
                panel.Display(layout);
                var current = Measure();
                Console.WriteLine($"Content frame after redraw: {current}");
                Assert.Equal(new Rect(initial.X, initial.Y, PanelLayout.Width, layout.Height), current);
                var page = Get(Get(host, "subviews"), "lastObject");
                Assert.Equal(new Rect(0, 0, PanelLayout.Width, layout.Height), ReadFrame(page, Sel("frame")));
            }
            panel.Close();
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
