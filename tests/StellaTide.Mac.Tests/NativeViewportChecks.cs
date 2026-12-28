using System.Runtime.InteropServices;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Settings;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Mac.Views;
using StellaTide.Views.ViewModels;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Tests;

// Run on the main AppKit thread with the existing visible test popover.
internal static class NativeViewportChecks
{
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern Pair CellSize(nint cell, nint selector, Rect bounds);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern byte CGColorEqualToColor(nint first, nint second);

    // Layout and identity checks inspect the document directly. Keep those
    // independent of the test Mac's screen, Dock and menu bar configuration.
    internal static nint DisplayFullPage(this NativePanel panel, PanelLayout layout, Command? focus = null)
    {
        panel.Display(layout, focus, availableHeight: layout.Height);
        var host = Get(Get(panel.Popover, "contentViewController"), "view");
        var page = Get(Get(host, "subviews"), "lastObject");
        Assert.NotEqual(0, page);
        Assert.False(Flag(page, "isKindOfClass:", Class("NSScrollView")),
            $"Unexpected scroll view for a full {layout.Height}-point page.");
        // Check before sending objectAtIndex: to an unexpected AppKit view.
        Assert.Equal(layout.Parts.Count, (int)Get(Get(page, "subviews"), "count"));
        return page;
    }

    internal static void CheckCaption(nint view, Caption caption)
    {
        // Session titles, paths and dynamic detail values have their own
        // deliberate truncation rules. Only measure fixed UI text here.
        bool wrapped = caption.Style is LabelStyle.Hint or LabelStyle.Warning;
        if (!wrapped && caption.Style is not (LabelStyle.Limit or LabelStyle.Heading or LabelStyle.Plan or LabelStyle.Progress))
            return;
        Assert.Equal(caption.Value, Managed(Get(view, "stringValue")));
        if (caption.Value.Length == 0) return;
        var frame = GetRect(view, "frame");
        // Constrain only the width, otherwise AppKit can return a clipped height.
        var size = wrapped
            ? CellSize(Get(view, "cell"), Sel("cellSizeForBounds:"), new(0, 0, frame.Width, 1000))
            : IntrinsicSize(view);
        bool fits = wrapped ? size.Y > 0 && size.Y <= frame.Height : size.X > 0 && size.X <= frame.Width;
        Assert.True(fits, $"{caption.Style} needs {size} in {frame}: {caption.Value}");
    }

    internal static void Run(NativePanel panel, Func<Rect> measure, IEnumerable<PanelLayout> shortPages)
    {
        var host = Get(Get(panel.Popover, "contentViewController"), "view");
        nint Root() => Get(Get(host, "subviews"), "lastObject");
        nint Page() => Get(Root(), "documentView");
        nint Child(int index) => Get(Get(Page(), "subviews"), "objectAtIndex:", index);
        Rect Visible() => GetRect(Get(Root(), "contentView"), "documentVisibleRect");
        double Top() => GetRect(Page(), "frame").Height - Visible().Height - Visible().Y;
        var today = new DateOnly(2027, 1, 3);
        var history = TokenHistory.From(new TokenActivitySummary(360, 90, 90, 2, 2,
            [new(today.AddDays(-1), 270), new(today, 90)]), today);
        var page = new PanelLayout(490,
        [
            new Control(new(302, 12, 32, 32), "Settings", Command.Settings, "gearshape", Badge: true),
            new SessionDot(new(18, 24, 10, 10), CodexTurnStatus.Completed),
            new Caption(new(40, 18, 220, 24), "Progress", LabelStyle.Progress),
            new ScrollText(new(18, 250, 316, 80), string.Concat(Enumerable.Repeat("Example\n", 20))),
            new Control(new(190, 446, 148, 30), "Download", Command.Download),
            new TokenPanel(new(18, 52, 316, 184), history, new())
        ]);

        void CheckVisible(nint child)
        {
            var frame = GetRect(child, "frame");
            var visible = Visible();
            Assert.InRange(frame.Y, visible.Y, visible.Y + visible.Height - frame.Height);
            Assert.InRange(frame.X, visible.X, visible.X + visible.Width - frame.Width);
        }

        void CheckFocus(int index)
        {
            var child = Child(index);
            CheckVisible(child);
            if (Flag(child, "acceptsFirstResponder"))
                Assert.Equal(child, Get(Get(child, "window"), "firstResponder"));
        }

        panel.Display(page, pageKey: 1, availableHeight: 200);
        Assert.Equal(200, measure().Height);
        Assert.True(Flag(Root(), "isKindOfClass:", Class("NSScrollView")));
        Assert.True(Flag(Root(), "hasVerticalScroller"));
        Assert.False(Flag(Root(), "hasHorizontalScroller"));
        Assert.Equal(200, GetRect(Root(), "frame").Height);
        Assert.Equal(PanelLayout.Width, Visible().Width);
        Assert.Equal(0, Top());
        CheckAppearance(panel, Page(), Child(1), Child(5));

        var scroll = Root();
        var notes = Child(3);
        var clip = Get(scroll, "contentView");
        SetPair(clip, "scrollToPoint:", 0, 160);
        Send(scroll, "reflectScrolledClipView:", clip);
        double top = Top();
        Assert.True(top > 0);
        var progress = page with { Parts = [.. page.Parts] };
        progress.Parts[2] = ((Caption)progress.Parts[2]) with { Value = "Updated" };
        panel.Display(progress, pageKey: 1, availableHeight: 200);
        Assert.Equal(scroll, Root());
        Assert.Equal(notes, Child(3));
        Assert.Equal(top, Top());

        // A smaller visible frame and a structural update keep the top offset.
        panel.Display(progress, pageKey: 1, availableHeight: 160);
        Assert.Equal(160, measure().Height);
        Assert.Equal(160, GetRect(Root(), "frame").Height);
        Assert.Equal(notes, Child(3));
        Assert.Equal(top, Top());
        panel.Display(progress with { Height = 520 }, pageKey: 1, availableHeight: 160);
        Assert.Equal(notes, Child(3));
        Assert.Equal(top, Top());
        panel.Display(page, Command.Download, pageKey: 1, availableHeight: 160);
        measure();
        CheckFocus(4);
        panel.Display(page, Command.Settings, pageKey: 1, availableHeight: 160);
        CheckFocus(0);
        panel.Display(page, Command.Download, pageKey: 1, availableHeight: 160);
        panel.Display(page, pageKey: 2, availableHeight: 160);
        Assert.Equal(0, Top());

        panel.Display(page, pageKey: 2, availableHeight: page.Height);
        Assert.Equal(page.Height, measure().Height);
        Assert.False(Flag(Root(), "isKindOfClass:", Class("NSScrollView")));
        Assert.Equal(new Rect(0, 0, PanelLayout.Width, page.Height), GetRect(Root(), "frame"));
        int pageKey = 2;
        foreach (var layout in shortPages)
        {
            panel.Display(layout, pageKey: ++pageKey, availableHeight: 160);
            Assert.Equal(160, measure().Height);
            Assert.True(Flag(Root(), "isKindOfClass:", Class("NSScrollView")));
            Assert.Equal(layout.Parts.Count, (int)Get(Get(Page(), "subviews"), "count"));
            Assert.Equal(0, Top());
            for (int i = 0; i < layout.Parts.Count; i++)
            {
                if (layout.Parts[i] is Caption caption) CheckCaption(Child(i), caption);
                if (layout.Parts[i] is not (Control or PluginSwitch or GeneralPicker or ChannelPicker or AnalysisRangePicker)) continue;
                var child = Child(i);
                Reveal(child);
                CheckVisible(child);
                if (layout.Parts[i] is Control { ResetChoice: not null } reset)
                    Assert.Same(reset, panel.ResetControl(child));
                if (layout.Parts[i] is GeneralPicker picker)
                    Assert.Same(picker, panel.CurrentPart(child));
                if (layout.Parts[i] is AnalysisRangePicker range)
                {
                    var previous = Top();
                    var changed = layout with { Parts = [.. layout.Parts] };
                    changed.Parts[i] = range with { Range = UsageAnalysisRange.Last28Days };
                    panel.Display(changed, pageKey: pageKey, availableHeight: 160);
                    Assert.Equal(child, Child(i));
                    Assert.Equal(2, (int)Get(child, "selectedSegment"));
                    Assert.Equal(previous, Top());
                }
            }
        }
        panel.Clear();
        Assert.Equal(0, (int)Get(Get(host, "subviews"), "count"));
    }

    private static void CheckAppearance(NativePanel panel, nint page, nint dot, nint tokenPanel)
    {
        var app = Get(Class("NSApplication"), "sharedApplication");
        var system = Get(app, "effectiveAppearance");
        var contrast = Flag(Get(Class("NSWorkspace"), "sharedWorkspace"), "accessibilityDisplayShouldIncreaseContrast");
        var previousTheme = Dialogs.Theme;
        try
        {
            foreach (var theme in new[] { ThemePreference.Light, ThemePreference.Dark })
            {
                var name = MacGeneralPreferences.AppearanceName(theme);
                Assert.NotNull(name);
                var appearance = Get(Class("NSAppearance"), "appearanceNamed:", Str(name));
                Assert.NotEqual(0, appearance);
                panel.SetAppearance(appearance);
                Send(page, "displayIfNeeded");
                Assert.Equal(system, Get(app, "effectiveAppearance"));
                Assert.Equal(theme == ThemePreference.Dark, ActivityImage.Dark(page));
                Assert.Equal(contrast, HighContrast(page));
                Assert.Equal(ActivityImage.Dark(page), ActivityImage.Dark(tokenPanel));
                Assert.Equal(contrast, HighContrast(tokenPanel));
                Dialogs.Theme = theme;
                var window = Get(Dialogs.ResetAlert(ResetText.Enable), "window");
                Assert.Equal(theme == ThemePreference.Dark, ActivityImage.Dark(window));
                Assert.Equal(contrast, HighContrast(window));
                var actual = Get(Get(dot, "layer"), "backgroundColor");
                Assert.NotEqual(0, actual);
                if (!HighContrast(page))
                {
                    var expected = Get(MenuActivityIcon.Color(page, CodexTurnStatus.Completed), "CGColor");
                    Assert.NotEqual(0, CGColorEqualToColor(expected, actual));
                }
            }
        }
        finally
        {
            Dialogs.Theme = previousTheme;
            panel.SetAppearance(0);
        }
        Assert.Equal(ActivityImage.Dark(app), ActivityImage.Dark(page));
        Assert.Equal(contrast, HighContrast(page));
    }
}
