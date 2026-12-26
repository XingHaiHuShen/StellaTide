using StellaTide.Localization;
using StellaTide.Mac.Infrastructure.AppKit;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal sealed class NativePanel
{
    private readonly nint _target;
    private readonly nint _logo;
    private readonly nint _meterClass;
    private readonly nint _host;
    private readonly Dictionary<nint, Meter> _meters = [];
    private readonly NativeTokenPanel _tokens = new();
    private nint _page;
    private PanelLayout? _layout;

    internal nint Popover { get; }
    internal bool IsVisible => Flag(Popover, "isShown");

    internal NativePanel(nint target)
    {
        _target = target;
        _logo = BrandIcon.Load(template: false);
        _meterClass = NativeClass.Create("STQuotaBar", "NSView", cls =>
            NativeClass.Bind<NativeClass.DrawMethod>(cls, "drawRect:", DrawMeter, "v@:{CGRect={CGPoint=dd}{CGSize=dd}}"));

        _host = View(Class("NSView"), new Rect(0, 0, PanelLayout.Width, 160));
        nint controller = New("NSViewController");
        Send(controller, "setView:", _host);
        Popover = New("NSPopover");
        Send(Popover, "setContentViewController:", controller);
        Send(controller, "release");
        Send(Popover, "setBehavior:", 1); // NSPopoverBehaviorTransient
        Send(Popover, "setDelegate:", target);
    }

    internal void Close() => Send(Popover, "performClose:", 0);

    internal void Clear()
    {
        _layout = null;
        _meters.Clear();
        _tokens.Clear();
        if (_page == 0) return;
        // A control may still be dispatching its action from this page.
        Get(Get(_page, "retain"), "autorelease");
        Send(_page, "removeFromSuperview");
        _page = 0;
    }

    internal void Display(PanelLayout layout)
    {
        // Preserve keyboard focus, tooltips and scrolling while session ages,
        // optional names, module selections or download progress change.
        if (_layout != null && layout.CanUpdateInPlace(_layout))
        {
            var children = Get(_page, "subviews");
            for (int i = 0; i < layout.Parts.Count; ++i)
            {
                if (layout.Parts[i] == _layout.Parts[i]) continue;
                var child = Get(children, "objectAtIndex:", i);
                if (layout.Parts[i] is PluginSwitch toggle)
                {
                    Send(child, "setState:", toggle.Checked ? 1 : 0);
                }
                else if (layout.Parts[i] is Control { Action: Command.Refresh } refresh)
                {
                    Set(child, "setEnabled:", refresh.Enabled);
                }
                else if (layout.Parts[i] is Meter meter)
                {
                    _meters[child] = meter;
                    Set(child, "setNeedsDisplay:", true);
                }
                else if (layout.Parts[i] is TokenPanel tokens)
                {
                    _tokens.Update(tokens);
                }
                else if (layout.Parts[i] is Caption caption)
                {
                    Send(child, "setStringValue:", Str(caption.Value));
                    if (caption.Style is LabelStyle.Path or LabelStyle.Session) Send(child, "setToolTip:", Str(caption.Value));
                }
            }
            _layout = layout;
            return;
        }

        // Swap only the page inside the controller. Replacing the whole popover
        // closes it and makes refreshing steal focus from the status button.
        Clear();
        nint page = View(Class("NSView"), new Rect(0, 0, PanelLayout.Width, layout.Height));
        foreach (var part in layout.Parts)
        {
            var frame = part.Bounds;
            frame = frame with { Y = layout.Height - frame.Y - frame.Height };
            var child = part switch
            {
                Caption caption => Label(caption),
                Control control => Button(control),
                PluginSwitch toggle => ModuleCheckbox(toggle),
                ChannelPicker picker => UpdateChannel(picker, frame),
                ScrollText notes => ScrollingNotes(notes),
                SessionDot dot => Dot(dot, frame),
                Meter meter => Bar(meter, frame),
                TokenPanel tokens => _tokens.Create(tokens, frame),
                Rule => Separator(),
                Logo => Get(Class("NSImageView"), "imageViewWithImage:", _logo),
                _ => throw new InvalidOperationException()
            };
            Frame(child, frame);
            Send(page, "addSubview:", child);
            if (part is Control { Badge: true }) AddUpdateDot(child, frame.Width, frame.Height);
        }
        // AppKit positions the controller's root view inside the popover.
        // Only the page uses a local (0, 0) origin, including on a live refresh.
        SetPair(Popover, "setContentSize:", PanelLayout.Width, layout.Height);
        Send(_host, "addSubview:", page);
        _page = page;
        _layout = layout;
    }

    private nint Dot(SessionDot dot, Rect frame)
    {
        var view = View(Class("NSView"), frame);
        Set(view, "setWantsLayer:", true);
        var layer = Get(view, "layer");
        Real(layer, "setCornerRadius:", frame.Width / 2);
        Send(layer, "setBackgroundColor:", Get(MenuActivityIcon.Color(_host, dot.Status), "CGColor"));
        return view;
    }

    private static nint Separator()
    {
        nint rule = Get(New("NSBox"), "autorelease");
        Send(rule, "setBoxType:", 2);
        return rule;
    }

    private static nint Label(Caption text)
    {
        var label = Get(Class("NSTextField"), text.Style is LabelStyle.Warning or LabelStyle.Hint
            ? "wrappingLabelWithString:" : "labelWithString:", Str(text.Value));
        var (size, weight, color) = text.Style switch
        {
            LabelStyle.Heading => (16d, .23, "labelColor"),
            LabelStyle.Limit => (14d, .23, "labelColor"),
            LabelStyle.Session => (13d, .16, "labelColor"),
            LabelStyle.Value => (18d, .23, "labelColor"),
            LabelStyle.Plan or LabelStyle.Progress => (12d, .23, "secondaryLabelColor"),
            LabelStyle.Positive => (12d, .18, "systemGreenColor"),
            LabelStyle.Negative or LabelStyle.Warning => (12d, .18, "systemOrangeColor"),
            _ => (12d, 0d, "secondaryLabelColor")
        };
        Send(label, "setFont:", Font(size, weight));
        Send(label, "setTextColor:", Get(Class("NSColor"), color));
        // Apple silicon macOS uses the iOS ABI value for NSTextAlignmentRight.
        if (text.Right) Send(label, "setAlignment:", 2);
        if (text.Style is LabelStyle.Path or LabelStyle.Session)
        {
            Send(label, "setLineBreakMode:", text.Style == LabelStyle.Path ? 5 : 4);
            Send(label, "setToolTip:", Str(text.Value));
        }
        return label;
    }

    private nint Button(Control item)
    {
        var symbol = item.Symbol == null ? 0 : Get(Class("NSImage"),
            "imageWithSystemSymbolName:accessibilityDescription:", Str(item.Symbol), Str(item.Name));
        string method = item.Action == Command.CheckOnLaunch ? "checkboxWithTitle:target:action:"
            : item.Checked.HasValue ? "radioButtonWithTitle:target:action:"
            : symbol != 0 ? "buttonWithImage:target:action:" : "buttonWithTitle:target:action:";
        nint button = Get(Class("NSButton"), method, symbol != 0 ? symbol : Str(item.Name), _target, Sel("performAction:"));
        Send(button, "setTag:", (nint)item.Action);
        Set(button, "setEnabled:", item.Enabled);
        if (item.Checked is { } selected) Send(button, "setState:", selected ? 1 : 0);
        if (symbol != 0)
        {
            Set(button, "setBordered:", false);
            Send(button, "setToolTip:", Str(item.Name));
            Send(button, "setAccessibilityLabel:", Str(item.Name));
        }
        return button;
    }

    private nint ModuleCheckbox(PluginSwitch toggle)
    {
        var button = Get(Class("NSButton"), "checkboxWithTitle:target:action:",
            Str(toggle.Name), _target, Sel("togglePlugin:"));
        Send(button, "setTag:", toggle.Id);
        Send(button, "setState:", toggle.Checked ? 1 : 0);
        Set(button, "setEnabled:", toggle.Enabled);
        return button;
    }

    private nint UpdateChannel(ChannelPicker picker, Rect frame)
    {
        var button = PopUpButton(frame);
        void Add(string title, ChannelAction action)
        {
            Send(button, "addItemWithTitle:", Str(title));
            Send(Get(button, "lastItem"), "setTag:", (nint)action);
        }

        Add(Strings.Get("Update_Anonymous"), ChannelAction.Anonymous);
        Add(Strings.Get("Update_Personal"), ChannelAction.Personal);
        if (picker.HasToken)
        {
            Send(Get(button, "menu"), "addItem:", Get(Class("NSMenuItem"), "separatorItem"));
            Add(Text("更换令牌…", "Replace token…"), ChannelAction.Replace);
            Add(Text("移除令牌…", "Remove token…"), ChannelAction.Remove);
        }
        ShowPreferredChannel(button, picker.Personal);
        Send(button, "setAccessibilityLabel:", Str(Strings.Get("Update_Channel")));
        Send(button, "setTarget:", _target);
        Send(button, "setAction:", Sel("selectChannel:"));
        Set(button, "setEnabled:", picker.Enabled);
        return button;
    }

    internal static ChannelAction ReadChannelAction(nint picker, bool personal)
    {
        // AppKit selects even the token commands before dispatch. Only a
        // successful change of preference should update the visible channel.
        var action = (ChannelAction)(int)Get(Get(picker, "selectedItem"), "tag");
        ShowPreferredChannel(picker, personal);
        return action;
    }

    private static void ShowPreferredChannel(nint picker, bool personal) =>
        Flag(picker, "selectItemWithTag:", (nint)(personal ? ChannelAction.Personal : ChannelAction.Anonymous));

    private static void AddUpdateDot(nint button, double width, double height)
    {
        // A layer has no AppKit hit target. The whole gear still works as one button.
        Set(button, "setWantsLayer:", true);
        var layer = Get(button, "layer");
        var dot = Get(Class("CALayer"), "layer");
        Send(dot, "setName:", Str("StellaTideUpdateDot"));
        Frame(dot, new Rect(width - 10, Flag(layer, "isGeometryFlipped") ? 3 : height - 10, 7, 7));
        Real(dot, "setCornerRadius:", 3.5);
        Send(dot, "setBackgroundColor:", Get(Get(Class("NSColor"), "systemRedColor"), "CGColor"));
        Send(layer, "addSublayer:", dot);
    }

    private static nint ScrollingNotes(ScrollText notes)
    {
        var scroller = Get(Class("NSTextView"), "scrollableTextView");
        var text = Get(scroller, "documentView");
        Set(scroller, "setDrawsBackground:", false);
        Set(scroller, "setAutohidesScrollers:", true);
        Set(text, "setDrawsBackground:", false);
        Set(text, "setEditable:", false);
        Set(text, "setRichText:", false);
        Real(Get(text, "textContainer"), "setLineFragmentPadding:", 0);
        Send(text, "setString:", Str(notes.Text));
        Send(text, "setFont:", Font(12, 0));
        Send(text, "setTextColor:", Get(Class("NSColor"), "labelColor"));
        return scroller;
    }

    private nint Bar(Meter meter, Rect frame)
    {
        var view = View(_meterClass, frame);
        _meters.Add(view, meter);
        return view;
    }

    private void DrawMeter(nint view, nint command, Rect dirty)
    {
        try
        {
            if (!_meters.TryGetValue(view, out var meter)) return;
            var bounds = meter.Bounds with { X = 0, Y = 0 };
            var color = Class("NSColor");
            var outline = Rounded(bounds, bounds.Height / 2);
            Send(Get(color, "separatorColor"), "setFill");
            Send(outline, "fill");
            Send(outline, "addClip");

            var (solid, striped) = meter.Widths;
            var tint = Get(color, meter.Row.Remaining switch
            {
                <= 10 => "systemRedColor",
                <= 25 => "systemOrangeColor",
                _ => "controlAccentColor"
            });
            Send(tint, "setFill");
            if (solid > 0) Send(Rounded(bounds with { Width = solid }, 0), "fill");
            if (striped == 0) return;
            Send(Rounded(new Rect(solid, 0, striped, bounds.Height), 0), "addClip");
            var stripes = Get(Class("NSBezierPath"), "bezierPath");
            for (double x = solid - Meter.StripeSpacing; x < solid + striped; x += Meter.StripeSpacing)
            {
                SetPair(stripes, "moveToPoint:", x, 0);
                SetPair(stripes, "lineToPoint:", x + 3.5, bounds.Height);
            }
            Send(tint, "setStroke");
            Real(stripes, "setLineWidth:", 1.8);
            Send(stripes, "stroke");
        }
        catch (Exception)
        {
            // Never unwind into an Objective-C callback. The percentage is still readable.
            Console.Error.WriteLine("StellaTide · MAC_METER_FAILED");
        }
    }
}
