using System.Runtime.InteropServices;
using StellaTide.Mac.Infrastructure.AppKit;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Tests;

internal static class NativeTokenPanelChecks
{
    private const string Runtime = "/usr/lib/libobjc.A.dylib";

    [DllImport(Runtime, EntryPoint = "objc_msgSend")]
    private static extern Pair ConvertPoint(nint view, nint selector, Pair point, nint toView);

    [DllImport(Runtime, EntryPoint = "objc_msgSend")]
    private static extern nint MouseEvent(nint cls, nint selector, nuint type, Pair point, nuint flags,
        double timestamp, nint windowNumber, nint context, nint eventNumber, nint clickCount, float pressure);

    [DllImport(Runtime, EntryPoint = "objc_msgSend")]
    private static extern byte SendAction(nint control, nint selector, nint action, nint target);

    internal static void Check(nint root)
    {
        var sections = Assert.Single(Children(root), v => Is(v, "NSSegmentedControl"));
        var chart = Assert.Single(Children(root).SelectMany(Children), v => Is(v, "NSSlider"));
        var daily = Get(chart, "superview");
        var picker = Assert.Single(Children(daily), v => Is(v, "NSPopUpButton"));
        var count = Assert.Single(Children(daily), HasValue);
        var arrows = Children(daily).Where(v => Is(v, "NSButton") && v != picker).ToArray();
        Assert.Equal(2, arrows.Length);
        Assert.Equal(2, (int)Get(sections, "segmentCount"));
        Assert.Equal(28, (int)Get(picker, "numberOfItems"));
        Assert.Equal(28, (int)Get(chart, "numberOfTickMarks"));
        Assert.True(Flag(chart, "allowsTickMarkValuesOnly"));
        Assert.True(Get(Get(chart, "trackingAreas"), "count") > 0);
        Assert.InRange(IntrinsicSize(sections).X, 1, 164);
        foreach (var view in new[] { chart, picker, sections, arrows[0], arrows[1] })
        {
            Assert.Equal(chart, Get(view, "target"));
            Assert.Equal(Sel("selectToken:"), Get(view, "action"));
            Assert.False(string.IsNullOrEmpty(Managed(Get(view, "accessibilityLabel"))));
        }

        var originalSection = Get(sections, "selectedSegment");
        Switch(0);
        var originalDay = Get(chart, "integerValue");
        var window = Get(chart, "window");
        var focus = Get(window, "firstResponder");
        try
        {
            for (int day = 0; day < 28; day++)
            {
                Choose(day);
                CheckValue(count, 168);
                Assert.InRange(IntrinsicSize(picker).X, 1, 92);
            }
            Choose(14);
            var beforeHover = Get(window, "firstResponder");
            Move("mouseMoved:", 5, 0);
            Assert.Equal(beforeHover, Get(window, "firstResponder"));
            Assert.Equal(0, Selected());
            Assert.Equal(14, (int)Get(chart, "integerValue"));
            Assert.False(Flag(arrows[0], "isEnabled"));
            Send(chart, "mouseExited:", 0);
            Assert.Equal(14, Selected());
            Move("mouseDown:", 1, 4);
            Move("mouseUp:", 2, 4);
            Send(chart, "mouseExited:", 0);
            Assert.Equal(4, Selected());
            Move("mouseDown:", 1, 3);
            Move("mouseDragged:", 6, 8);
            Send(chart, "mouseExited:", 0);
            Assert.Equal(8, Selected());
            Move("mouseUp:", 2, 9);
            Assert.Equal(9, (int)Get(chart, "integerValue"));
            Send(arrows[0], "performClick:", 0);
            Assert.Equal(8, Selected());
            Send(arrows[1], "performClick:", 0);
            Assert.Equal(9, Selected());

            // Exercise the same target/action as a keyboard or VoiceOver change.
            Send(chart, "setIntegerValue:", 27);
            Dispatch(chart);
            Assert.Equal(27, Selected());
            Assert.False(Flag(arrows[1], "isEnabled"));
            Move("mouseDown:", 1, 1);
            Switch(1);
            Assert.True(Flag(daily, "isHidden"));
            var summary = Assert.Single(Children(root), view =>
                Children(view).Count(child => Is(child, "NSTextField")) == 10);
            Assert.False(Flag(summary, "isHidden"));
            var values = Children(summary).Where(HasValue).ToArray();
            Assert.Equal(5, values.Length);
            foreach (var value in values) CheckValue(value, 182);
            Switch(0);
            Assert.True(Flag(summary, "isHidden"));
            Assert.False(Flag(daily, "isHidden"));
            Move("mouseUp:", 2, 3);
            Assert.Equal(27, Selected());
        }
        finally
        {
            Switch(0);
            Choose(originalDay);
            Switch(originalSection);
            Flag(window, "makeFirstResponder:", focus);
        }

        int Selected() => (int)Get(picker, "indexOfSelectedItem");
        void Choose(nint index)
        {
            Send(picker, "selectItemAtIndex:", index);
            Dispatch(picker);
            Assert.Equal(index, Get(chart, "integerValue"));
            Assert.Equal((int)index, Selected());
        }
        void Switch(nint index)
        {
            Send(sections, "setSelectedSegment:", index);
            Dispatch(sections);
        }
        void Move(string method, nuint type, int day)
        {
            // Dispatch directly to this test view. No system input or accessibility permission.
            var point = ConvertPoint(chart, Sel("convertPoint:toView:"), new Pair((day + .5) * 11, 45), 0);
            var evt = MouseEvent(Class("NSEvent"),
                Sel("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
                type, point, 0, 0, Get(Get(chart, "window"), "windowNumber"), 0, 1, 1, 0);
            Assert.NotEqual(0, evt);
            Send(chart, method, evt);
        }
    }

    private static void Dispatch(nint sender) =>
        Assert.NotEqual(0, SendAction(sender, Sel("sendAction:to:"), Get(sender, "action"), Get(sender, "target")));

    private static bool Is(nint view, string type) => Flag(view, "isKindOfClass:", Class(type));

    private static bool HasValue(nint view) => Is(view, "NSTextField") && Get(view, "toolTip") != 0;

    private static void CheckValue(nint field, int width)
    {
        var value = Managed(Get(field, "stringValue"));
        Assert.False(string.IsNullOrEmpty(value));
        Assert.Contains(value, Managed(Get(field, "toolTip")), StringComparison.Ordinal);
        Assert.InRange(IntrinsicSize(field).X, 1, width);
    }

    private static IEnumerable<nint> Children(nint view)
    {
        var children = Get(view, "subviews");
        int count = (int)Get(children, "count");
        for (int i = 0; i < count; i++) yield return Get(children, "objectAtIndex:", i);
    }
}
