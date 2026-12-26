using StellaTide.Mac.Infrastructure.AppKit;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal sealed class NativeTokenPanel
{
    private static readonly Rect Plot = new(4, 31, 308, 75);
    private static readonly int[] Ticks = [0, 7, 14, 21, 27];
    private static readonly nint ChartClass = NativeClass.Create("STTokenChart", "NSSlider", Register);
    // Only the AppKit thread touches this map. The page keeps the slider
    // alive even while hidden, so all weak control targets remain valid.
    private static readonly Dictionary<nint, NativeTokenPanel> Active = [];
    private readonly nint[] _ticks = new nint[Ticks.Length];
    private readonly (nint Label, nint Value)[] _metrics = new (nint, nint)[5];
    private TokenPanel? _panel;
    private nint _chart, _sections, _daily, _summary, _count, _previous, _picker, _next;

    internal nint Create(TokenPanel panel, Rect frame)
    {
        Clear();
        var root = View(Class("NSView"), frame);
        _chart = View(ChartClass, Plot);
        var title = Text("Token 活动", "Token activity");
        Label(root, new(0, 149, 150, 22), title, 14, .23);
        _sections = Control(root, View(Class("NSSegmentedControl"), default), new(152, 146, 164, 30), title);
        Send(_sections, "setSegmentCount:", 2);
        Send(_sections, "setLabel:forSegment:", Str(Text("近 28 天", "28 days")), 0);
        Send(_sections, "setLabel:forSegment:", Str(Text("汇总", "Summary")), 1);
        FitControl(_sections, 164);

        _daily = View(Class("NSView"), new(0, 0, frame.Width, 143));
        _summary = View(Class("NSView"), new(0, 0, frame.Width, 143));
        Send(root, "addSubview:", _daily);
        Send(root, "addSubview:", _summary);
        _count = Label(_daily, new(0, 111, 168, 28), "", 20, .23);
        _previous = Arrow(168, "chevron.left", Text("前一天", "Previous day"));
        _picker = Control(_daily, PopUpButton(default), new(196, 111, 92, 30), Text("选择日期", "Select day"));
        _next = Arrow(288, "chevron.right", Text("后一天", "Next day"));

        // The slider owns keyboard navigation and accessibility increments.
        // Pointer previews change the readout without moving its pinned value.
        Real(_chart, "setMinValue:", 0);
        Real(_chart, "setMaxValue:", panel.History.Days.Length - 1);
        Send(_chart, "setNumberOfTickMarks:", panel.History.Days.Length);
        Set(_chart, "setAllowsTickMarkValuesOnly:", true);
        Control(_daily, _chart, Plot, Text("每日 Token 用量", "Daily tokens"));
        TrackPointer(_chart);
        for (int i = 0; i < Ticks.Length; i++)
        {
            var x = Math.Clamp(Plot.X + (Ticks[i] + .5) * Plot.Width / panel.History.Days.Length - 24, 0, 268);
            _ticks[i] = Label(_daily, new(x, 9, 48, 17), "", 11, 0);
            Send(_ticks[i], "setAlignment:", i == 0 ? 0 : i == Ticks.Length - 1 ? 2 : 1);
            Set(_ticks[i], "setAccessibilityElement:", false);
        }
        for (int i = 0; i < _metrics.Length; i++)
        {
            var y = 119 - i * 26;
            var label = Label(_summary, new(0, y, 132, 18), "", 12, 0);
            Send(label, "setTextColor:", Get(Class("NSColor"), "secondaryLabelColor"));
            var value = Label(_summary, new(134, y, 182, 18), "", 12, .18);
            Send(value, "setAlignment:", 2);
            _metrics[i] = (label, value);
            if (i == 0) continue;
            var rule = Get(New("NSBox"), "autorelease");
            Send(rule, "setBoxType:", 2);
            Frame(rule, new(0, y + 22, frame.Width, 1));
            Send(_summary, "addSubview:", rule);
        }
        Active.Add(_chart, this);
        Update(panel);
        return root;
    }

    internal void Clear()
    {
        if (_chart == 0) return;
        Active.Remove(_chart);
        _panel?.Selection.CancelPreview();
        _panel = null;
        _chart = 0;
    }

    internal void RefreshAppearance() => Set(_chart, "setNeedsDisplay:", true);

    internal void Update(TokenPanel panel)
    {
        if (_chart == 0) return;
        var history = panel.History;
        if (_panel?.History.Today != history.Today)
        {
            panel.Selection.CancelPreview();
            Send(_picker, "removeAllItems");
            foreach (var day in history.Days) Send(_picker, "addItemWithTitle:", Str(day.DateLabel));
            FitControl(_picker, 92);
            for (int i = 0; i < Ticks.Length; i++)
                Send(_ticks[i], "setStringValue:", Str(history.Days[Ticks[i]].Tick));
        }
        _panel = panel;
        for (int i = 0; i < _metrics.Length; i++)
        {
            var metric = history.Metrics[i];
            Send(_metrics[i].Label, "setStringValue:", Str(metric.Label));
            FitValue(_metrics[i].Value, metric.Value, 182, 12);
        }
        ShowSection(panel);
    }

    private void ShowSection(TokenPanel panel)
    {
        bool summary = panel.Selection.Summary;
        Send(_sections, "setSelectedSegment:", summary ? 1 : 0);
        Set(_daily, "setHidden:", summary);
        Set(_summary, "setHidden:", !summary);
        if (!summary) ShowDay(panel);
    }

    private void ShowDay(TokenPanel panel)
    {
        var index = panel.Selection.Index(panel.History);
        var pinned = panel.Selection.PinnedIndex(panel.History);
        var days = panel.History.Days;
        var day = days[index];
        FitValue(_count, day.Value, 168, 20, day.Tooltip);
        Send(_picker, "selectItemAtIndex:", index);
        Set(_previous, "setEnabled:", index > 0);
        Set(_next, "setEnabled:", index < days.Length - 1);
        Send(_chart, "setIntegerValue:", pinned);
        var description = days[pinned].Tooltip;
        if (Flag(_chart, "respondsToSelector:", Sel("setAccessibilityValueDescription:")))
            Send(_chart, "setAccessibilityValueDescription:", Str(description));
        else
            Send(_chart, "setAccessibilityLabel:", Str(Text("每日 Token 用量", "Daily tokens") + " · " + description));
        for (int i = 0; i < Ticks.Length; i++)
        {
            bool selected = index == Ticks[i];
            Send(_ticks[i], "setFont:", Font(11, selected ? .23 : 0));
            Send(_ticks[i], "setTextColor:", Get(Class("NSColor"), selected ? "controlAccentColor" : "secondaryLabelColor"));
        }
        Set(_chart, "setNeedsDisplay:", true);
    }

    private static nint Label(nint parent, Rect frame, string text, double size, double weight)
    {
        var field = Get(Class("NSTextField"), "labelWithString:", Str(text));
        Send(field, "setFont:", Font(size, weight));
        Frame(field, frame);
        Send(parent, "addSubview:", field);
        return field;
    }

    // System padding varies with the macOS release. Keep regular controls
    // when they fit and use AppKit's small size for wider localized labels.
    private static void FitControl(nint control, int width)
    {
        if (IntrinsicSize(control).X <= width) return;
        Send(control, "setControlSize:", 1);
        Send(control, "setFont:", Font(11, 0));
    }

    private static void FitValue(nint label, string text, int width, double size, string? tooltip = null)
    {
        Send(label, "setStringValue:", Str(text));
        Send(label, "setToolTip:", Str(tooltip ?? text));
        // The system font's optical sizing changes with its point size. Check
        // the result again before displaying a full 64-bit count plus unit.
        while (true)
        {
            Send(label, "setFont:", Font(size, .23));
            var natural = IntrinsicSize(label).X;
            if (!double.IsFinite(natural) || natural <= width || size <= 8) return;
            size = Math.Max(8, Math.Floor(size * (width - 4) / natural));
        }
    }

    private nint Control(nint parent, nint control, Rect frame, string name)
    {
        Send(control, "setTarget:", _chart);
        Send(control, "setAction:", Sel("selectToken:"));
        Send(control, "setAccessibilityLabel:", Str(name));
        Frame(control, frame);
        Send(parent, "addSubview:", control);
        return control;
    }

    private nint Arrow(int x, string symbol, string name)
    {
        var image = Get(Class("NSImage"), "imageWithSystemSymbolName:accessibilityDescription:", Str(symbol), Str(name));
        var button = Get(Class("NSButton"), "buttonWithImage:target:action:", image, _chart, Sel("selectToken:"));
        Set(button, "setBordered:", false);
        Send(button, "setToolTip:", Str(name));
        return Control(_daily, button, new(x, 111, 28, 30), name);
    }

    private static void Register(nint cls)
    {
        void Bind(string selector, TokenPointer? pointer = null) =>
            NativeClass.Bind<NativeClass.ActionMethod>(cls, selector, (view, _, sender) =>
            {
                try
                {
                    if (!Active.TryGetValue(view, out var owner) || owner._panel is not { } panel) return;
                    if (pointer.HasValue) owner.Pointer(panel, pointer.Value, sender);
                    else owner.Select(panel, sender);
                }
                catch (Exception)
                {
                    // Never let an exception cross into the AppKit event loop.
                    Console.Error.WriteLine("StellaTide · MAC_TOKEN_ACTION_FAILED");
                }
            }, "v@:@");

        Bind("selectToken:");
        Bind("mouseEntered:", TokenPointer.Move);
        Bind("mouseMoved:", TokenPointer.Move);
        Bind("mouseExited:", TokenPointer.Exit);
        Bind("mouseDown:", TokenPointer.Down);
        Bind("mouseDragged:", TokenPointer.Drag);
        Bind("mouseUp:", TokenPointer.Up);
        NativeClass.Bind<NativeClass.DrawMethod>(cls, "drawRect:", Draw, "v@:{CGRect={CGPoint=dd}{CGSize=dd}}");
    }

    private void Select(TokenPanel panel, nint sender)
    {
        var selection = panel.Selection;
        if (sender == _sections)
        {
            selection.CancelPreview();
            selection.Summary = Get(sender, "selectedSegment") == 1;
            ShowSection(panel);
            return;
        }
        if (selection.Summary) return;
        int index;
        if (sender == _chart) index = (int)Get(sender, "integerValue");
        else if (sender == _picker) index = (int)Get(sender, "indexOfSelectedItem");
        else if (sender == _previous || sender == _next)
            index = selection.PinnedIndex(panel.History) + (sender == _next ? 1 : -1);
        else return;
        selection.Select(panel.History, index);
        ShowDay(panel);
    }

    private void Pointer(TokenPanel panel, TokenPointer action, nint mouseEvent)
    {
        var selection = panel.Selection;
        if (selection.Summary) return;
        var point = action == TokenPointer.Exit ? default : MousePosition(_chart, mouseEvent);
        if (action == TokenPointer.Move &&
            (point.X < 0 || point.X >= Plot.Width || point.Y < 0 || point.Y >= Plot.Height))
            action = TokenPointer.Exit;
        if (action == TokenPointer.Down) Flag(Get(_chart, "window"), "makeFirstResponder:", _chart);
        var old = selection.Index(panel.History);
        selection.Pointer(panel.History, action, point.X, Plot.Width);
        if (action == TokenPointer.Up || old != selection.Index(panel.History)) ShowDay(panel);
    }

    private static void Draw(nint view, nint command, Rect dirty)
    {
        try
        {
            if (!Active.TryGetValue(view, out var owner) || owner._panel is not { } panel) return;
            bool dark = ActivityImage.Dark(view);
            bool highContrast = HighContrast(view);
            bool flipped = Flag(view, "isFlipped");
            var days = panel.History.Days;
            var index = panel.Selection.Index(panel.History);
            var step = Plot.Width / days.Length;
            var colors = Class("NSColor");
            var fill = highContrast ? Get(colors, "systemBlueColor") : ActivityImage.Color(dark ? 0x548dce : 0x88bafa);
            var accent = highContrast ? Get(colors, "alternateSelectedControlTextColor") : ActivityImage.Color(dark ? 0x8cc8ff : 0x076cdb);
            var selection = highContrast ? Get(colors, "selectedContentBackgroundColor") : ActivityImage.Color(dark ? 0x293f5d : 0xe0edff);
            Send(Get(colors, highContrast ? "gridColor" : "separatorColor"), "setFill");
            Send(Rounded(new(0, 0, Plot.Width, 1), 0), "fill");
            Send(Rounded(new(0, Plot.Height - 1, Plot.Width, 1), 0), "fill");
            for (int x = 0; x + 3 <= Plot.Width; x += 6)
                Send(Rounded(new(x, Math.Floor(Plot.Height / 2), 3, 1), 0), "fill");
            Send(selection, "setFill");
            Send(Rounded(new(index * step, 0, step, Plot.Height), 4), "fill");
            for (int i = 0; i < days.Length; i++)
            {
                if (days[i].Fraction <= 0) continue;
                double height = Math.Max(1, days[i].Fraction * (Plot.Height - 3));
                double x = i * step + (step - 8) / 2;
                Send(i == index ? accent : fill, "setFill");
                // Square the lower corners on the baseline in either control orientation.
                Rect Bar(double h) => new(x, flipped ? Plot.Height - 1 - h : 1, 8, h);
                Send(Rounded(Bar(height), Math.Min(2.6, height / 2)), "fill");
                Send(Rounded(Bar(Math.Min(3, height)), 0), "fill");
            }
        }
        catch (Exception)
        {
            Console.Error.WriteLine("StellaTide · MAC_TOKEN_CHART_FAILED");
        }
    }
}
