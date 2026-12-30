using StellaTide.Application;
using StellaTide.Localization;
using StellaTide.Mac.Infrastructure.AppKit;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal sealed class NativePanel
{
    private readonly nint _target;
    private readonly nint _anchor;
    private readonly nint _logo;
    private readonly nint _meterClass;
    private readonly nint _pageClass;
    private readonly nint _host;
    private readonly Dictionary<nint, Meter> _meters = [];
    private readonly NativeTokenPanel _tokens = new();
    private nint _page;
    private nint _scroll;
    private int _pageKey;
    private int _height;
    private PanelLayout? _layout;

    internal nint Popover { get; }
    internal bool IsVisible => Flag(Popover, "isShown");

    internal int AvailableHeight
    {
        get
        {
            // The status item can move to another display while the popover is closed.
            var window = Get(_anchor, "window");
            var screen = Get(window, "screen");
            double? bottom = screen == 0 ? null : GetRect(window, "frame").Y;
            if (screen == 0) screen = Get(Get(_host, "window"), "screen");
            if (screen == 0) screen = Get(Class("NSScreen"), "mainScreen");
            return screen == 0 ? 600 : PanelViewport.AvailableHeight(GetRect(screen, "visibleFrame"), bottom);
        }
    }

    internal NativePanel(nint target, nint anchor)
    {
        _target = target;
        _anchor = anchor;
        _logo = BrandIcon.Load(template: false);
        _meterClass = NativeClass.Create("STQuotaBar", "NSView", cls =>
            NativeClass.Bind<NativeClass.DrawMethod>(cls, "drawRect:", DrawMeter, "v@:{CGRect={CGPoint=dd}{CGSize=dd}}"));
        _pageClass = NativeClass.Create("STPanelPage", "NSView", cls =>
            NativeClass.Bind<NativeClass.DrawMethod>(cls, "drawRect:", DrawColors, "v@:{CGRect={CGPoint=dd}{CGSize=dd}}"));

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

    internal void SetAppearance(nint appearance)
    {
        // Override the popover only. The status item follows the menu bar,
        // which can use a different appearance even in system mode.
        if (appearance == 0) appearance = Get(Get(Class("NSApplication"), "sharedApplication"), "effectiveAppearance");
        Send(Popover, "setAppearance:", appearance);
        Send(_host, "setAppearance:", appearance);
        Set(_page, "setNeedsDisplay:", true);
        foreach (var meter in _meters.Keys) Set(meter, "setNeedsDisplay:", true);
        _tokens.RefreshAppearance();
        int index = _layout?.Parts.FindIndex(part => part is Control { SessionStates: not null }) ?? -1;
        if (index >= 0 && _layout!.Parts[index] is Control { SessionStates: { } states })
            Send(Get(Get(_page, "subviews"), "objectAtIndex:", index), "setImage:", MenuActivityIcon.PanelImage(_host, states));
    }

    internal Part? CurrentPart(nint sender)
    {
        if (_page == 0 || _layout is null || !IsVisible) return null;
        var index = Get(Get(_page, "subviews"), "indexOfObjectIdenticalTo:", sender);
        return index >= 0 && index < _layout.Parts.Count ? _layout.Parts[(int)index] : null;
    }

    // A refresh can remove a button while AppKit is delivering its action.
    // Resolve the exact retained control, never a card by row or deadline.
    internal Control? ResetControl(nint sender) =>
        CurrentPart(sender) is Control { Enabled: true, Action: Command.UseReset or Command.ToggleAutoReset } control
            ? control : null;

    internal void Clear()
    {
        _layout = null;
        NativePin.Clear();
        _meters.Clear();
        _tokens.Clear();
        Detach();
        _page = 0;
    }

    private void Detach()
    {
        if (_page == 0) return;
        // Keep a dispatching control alive and allow the same document to
        // move between a plain host and a scroll view on a display change.
        Get(Get(_page, "retain"), "autorelease");
        if (_scroll != 0) Send(_scroll, "setDocumentView:", 0);
        Send(_scroll == 0 ? _page : _scroll, "removeFromSuperview");
        _scroll = 0;
    }

    internal void Display(PanelLayout layout, Command? focus = null, int pageKey = 0, int? availableHeight = null)
    {
        int height = PanelViewport.Height(layout.Height, availableHeight ?? AvailableHeight);
        bool samePage = _layout != null && _pageKey == pageKey;
        int count = samePage ? layout.Parts.Count : 0;
        Span<PartUpdate> updates = count <= 128 ? stackalloc PartUpdate[count] : new PartUpdate[count];
        bool update = samePage && layout.CanUpdateInPlace(_layout!, updates);
        bool resize = !update || height != _height;
        int index = focus is { } action ? layout.FocusIndex(action) : -1;
        nint child = 0;
        if (focus == null && samePage && resize)
        {
            var old = Get(Get(_host, "window"), "firstResponder");
            if (Flag(old, "isKindOfClass:", Class("NSControl")) && Flag(old, "isDescendantOf:", _page)
                && GetRect(old, "visibleRect").Height > 0)
            {
                if (update) child = old;
                else if (FocusedPart(old) is { } previous) index = PanelViewport.RestoredFocus(layout, previous);
            }
        }
        if (update) UpdatePage(layout, updates);
        if (resize)
        {
            double top = 0;
            if (samePage && _scroll != 0)
            {
                var clip = GetRect(Get(_scroll, "contentView"), "bounds");
                top = PanelViewport.OppositeOffset(_layout!.Height, clip.Height, clip.Y);
            }
            if (update) Detach();
            else BuildPage(layout, samePage);
            Mount(layout.Height, height, top);
            _height = height;
            _pageKey = pageKey;
        }
        if (index >= 0)
        {
            child = Get(Get(_page, "subviews"), "objectAtIndex:", index);
            if (layout.Parts[index] is CreditLink) child = Get(Get(child, "subviews"), "lastObject");
        }
        if (child == 0 || !Flag(child, "isEnabled")) return;
        var window = Get(_host, "window");
        if (window != 0) Flag(window, "makeFirstResponder:", child);
        if (_scroll != 0) Reveal(child);
    }

    private Part? FocusedPart(nint focus) =>
        CurrentPart(focus) ?? CurrentPart(Get(focus, "superview")) as CreditLink;

    private void UpdatePage(PanelLayout layout, ReadOnlySpan<PartUpdate> updates)
    {
        // Preserve keyboard focus, tooltips and scrolling while session ages,
        // optional names, module selections or download progress change.
        var children = Get(_page, "subviews");
        for (int i = 0; i < layout.Parts.Count; ++i)
        {
            if (updates[i] == PartUpdate.Keep) continue;
            var child = Get(children, "objectAtIndex:", i);
            var part = layout.Parts[i];
            switch (updates[i])
            {
                case PartUpdate.PluginSwitch:
                    Send(child, "setState:", ((PluginSwitch)part).Checked ? 1 : 0);
                    break;
                case PartUpdate.AnalysisRange:
                    Send(child, "setSelectedSegment:", ((AnalysisRangePicker)part).Selected);
                    break;
                case PartUpdate.AnalysisHitBar:
                    ((AnalysisHitBar)part).Update(child);
                    break;
                case PartUpdate.SessionImage:
                case PartUpdate.SessionDescription:
                    var icon = (Control)part;
                    if (updates[i] == PartUpdate.SessionImage)
                        Send(child, "setImage:", MenuActivityIcon.PanelImage(_host, icon.SessionStates!));
                    DescribeButton(child, icon.Name);
                    break;
                case PartUpdate.Pin:
                    // Keep the tracking area and first responder while the pin fills.
                    var pin = (Control)part;
                    var position = Get(child, "imagePosition");
                    Send(child, "setImage:", Get(Class("NSImage"), "imageWithSystemSymbolName:accessibilityDescription:",
                        Str(pin.Symbol!), Str(pin.Name)));
                    Send(child, "setImagePosition:", position);
                    DescribeButton(child, pin.Name);
                    break;
                case PartUpdate.Summary:
                    var footer = (Control)part;
                    Send(child, "setTitle:", Str(footer.Name));
                    if (footer.Bounds.Width > 200) FitSummary(child, footer);
                    break;
                case PartUpdate.Refresh:
                case PartUpdate.Credits:
                    var control = (Control)part;
                    Set(child, "setEnabled:", control.Enabled);
                    if (updates[i] == PartUpdate.Credits) DescribeButton(child, control.Name);
                    break;
                case PartUpdate.Meter:
                    _meters[child] = (Meter)part;
                    Set(child, "setNeedsDisplay:", true);
                    break;
                case PartUpdate.TokenChart:
                    _tokens.Update((TokenPanel)part);
                    break;
                case PartUpdate.CreditLink:
                    UpdateCreditLink(child, (CreditLink)part);
                    break;
                case PartUpdate.Caption:
                    var caption = (Caption)part;
                    Send(child, "setStringValue:", Str(caption.Value));
                    FormatLabel(child, caption);
                    break;
                default:
                    throw new InvalidOperationException();
            }
        }
        _layout = layout;
    }

    private void BuildPage(PanelLayout layout, bool samePage)
    {
        // Starting a download changes the action row. Keep the reader's
        // position in the release notes only while the text is unchanged.
        nint reader = 0;
        if (samePage && layout.Parts.Find(part => part is ScrollText) is ScrollText text)
        {
            int index = _layout!.Parts.FindIndex(part => part is ScrollText old && old.Text == text.Text);
            if (index >= 0) reader = Get(Get(_page, "subviews"), "objectAtIndex:", index);
        }
        // Swap only the page inside the controller. Replacing the whole popover
        // closes it and makes refreshing steal focus from the status button.
        Clear();
        nint page = View(_pageClass, new Rect(0, 0, PanelLayout.Width, layout.Height));
        nint centeredLogo = 0;
        foreach (var part in layout.Parts)
        {
            var frame = part.Bounds;
            frame = frame with { Y = layout.Height - frame.Y - frame.Height };
            var child = part switch
            {
                Caption caption => Label(caption),
                Control control => Button(control, page, layout.Height),
                PluginSwitch toggle => ModuleCheckbox(toggle),
                AnalysisRangePicker range => range.CreatePicker(_target),
                AnalysisHitBar hit => hit.Create(),
                ChannelPicker picker => UpdateChannel(picker, frame),
                GeneralPicker picker => GeneralSettingsPanel.CreatePicker(picker, _target),
                ScrollText notes => reader != 0 ? reader : ScrollingNotes(notes),
                SessionDot dot => Dot(dot, frame),
                Meter meter => Bar(meter, frame),
                TokenPanel tokens => _tokens.Create(tokens, frame),
                CreditLink link => CreditButton(link, frame),
                Rule => Separator(),
                Logo => Get(Class("NSImageView"), "imageViewWithImage:", _logo),
                _ => throw new InvalidOperationException()
            };
            if (part is Logo { CenterWithTitle: true }) centeredLogo = child;
            else if (centeredLogo != 0 && part is Caption { Style: LabelStyle.Heading })
            {
                // The layout reserves the widest title. Center the actual
                // AppKit text and logo together, keeping their gap constant.
                double width = Math.Min(frame.Width, Math.Ceiling(IntrinsicSize(child).X));
                double shift = (frame.Width - width) / 2;
                var icon = GetRect(centeredLogo, "frame");
                Frame(centeredLogo, icon with { X = icon.X + shift });
                frame = frame with { X = frame.X + shift, Width = width };
                centeredLogo = 0;
            }
            Frame(child, frame);
            Send(page, "addSubview:", child);
            if (part is Control { Badge: true }) AddUpdateDot(child, frame.Width, frame.Height);
        }
        _page = page;
        _layout = layout;
    }

    private void Mount(int documentHeight, int height, double top)
    {
        // AppKit positions the controller's root view inside the popover.
        // Only the page uses a local (0, 0) origin, including on a live refresh.
        if (height == documentHeight)
        {
            SetPair(Popover, "setContentSize:", PanelLayout.Width, height);
            Send(_host, "addSubview:", _page);
            return;
        }

        var outer = new Rect(0, 0, PanelLayout.Width, height);
        _scroll = View(Class("NSScrollView"), outer);
        Set(_scroll, "setDrawsBackground:", false);
        Set(_scroll, "setHasHorizontalScroller:", false);
        Set(_scroll, "setHasVerticalScroller:", true);
        Set(_scroll, "setAutohidesScrollers:", true);
        Send(_scroll, "setDocumentView:", _page);
        Send(_scroll, "tile");
        var clip = Get(_scroll, "contentView");
        // A permanently visible scroll bar takes space outside the document.
        double width = GetRect(clip, "bounds").Width;
        if (width > 0 && width < outer.Width)
        {
            outer = outer with { Width = outer.Width + (outer.Width - width) };
            Frame(_scroll, outer);
        }
        SetPair(Popover, "setContentSize:", outer.Width, height);
        Send(_host, "addSubview:", _scroll);
        SetPair(clip, "scrollToPoint:", 0, PanelViewport.OppositeOffset(documentHeight, GetRect(clip, "bounds").Height, top));
        Send(_scroll, "reflectScrolledClipView:", clip);
    }

    private nint Dot(SessionDot dot, Rect frame)
    {
        var view = View(Class("NSView"), frame);
        Set(view, "setWantsLayer:", true);
        var layer = Get(view, "layer");
        Real(layer, "setCornerRadius:", frame.Width / 2);
        Send(layer, "setBackgroundColor:", Get(DotColor(_host, dot.Status), "CGColor"));
        return view;
    }

    private static nint DotColor(nint view, CodexTurnStatus status) => !HighContrast(view)
        ? MenuActivityIcon.Color(view, status) : Get(Class("NSColor"), status switch
        {
            CodexTurnStatus.Running => "systemBlueColor",
            CodexTurnStatus.WaitingForApproval => "systemPurpleColor",
            CodexTurnStatus.WaitingForAnswer => "systemTealColor",
            CodexTurnStatus.Completed => "systemGreenColor",
            CodexTurnStatus.Failed => "systemRedColor",
            _ => "systemOrangeColor"
        });

    // CALayer stores a concrete CGColor. Resolve the semantic colors while
    // AppKit has the page's drawing appearance active, including high contrast.
    private void DrawColors(nint page, nint command, Rect dirty)
    {
        try
        {
            if (page != _page || _layout == null) return;
            var children = Get(page, "subviews");
            for (int i = 0; i < _layout.Parts.Count; i++)
            {
                if (_layout.Parts[i] is SessionDot dot)
                {
                    var layer = Get(Get(children, "objectAtIndex:", i), "layer");
                    Send(layer, "setBackgroundColor:", Get(DotColor(page, dot.Status), "CGColor"));
                }
                else if (_layout.Parts[i] is Control { Badge: true })
                {
                    var layers = Get(Get(Get(children, "objectAtIndex:", i), "layer"), "sublayers");
                    for (int j = 0; j < (int)Get(layers, "count"); j++)
                    {
                        var layer = Get(layers, "objectAtIndex:", j);
                        if (Managed(Get(layer, "name")) == "StellaTideUpdateDot")
                            Send(layer, "setBackgroundColor:", Get(Get(Class("NSColor"), "systemRedColor"), "CGColor"));
                    }
                }
            }
        }
        catch (Exception)
        {
            Console.Error.WriteLine("StellaTide · MAC_PANEL_COLORS_FAILED");
        }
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
            LabelStyle.Detail or LabelStyle.DetailValue => (13d, 0d, "labelColor"),
            LabelStyle.Value => (18d, .23, "labelColor"),
            LabelStyle.QuotaAmount => (24d, .23, "labelColor"),
            LabelStyle.Plan or LabelStyle.Progress => (12d, .23, "secondaryLabelColor"),
            LabelStyle.Positive => (12d, .18, "systemGreenColor"),
            LabelStyle.Negative or LabelStyle.Warning => (12d, .18, "systemOrangeColor"),
            _ => (12d, 0d, "secondaryLabelColor")
        };
        Send(label, "setFont:", Font(size, weight));
        Send(label, "setTextColor:", Get(Class("NSColor"), color));
        // Apple silicon macOS uses the iOS ABI value for NSTextAlignmentRight.
        if (text.Right) Send(label, "setAlignment:", 2);
        FormatLabel(label, text);
        return label;
    }

    private static void FormatLabel(nint label, Caption text)
    {
        if (text.Style is LabelStyle.Path or LabelStyle.Session)
        {
            Send(label, "setLineBreakMode:", text.Style == LabelStyle.Path ? 5 : 4);
            Send(label, "setToolTip:", Str(text.Value));
        }
        else if (text.Style is LabelStyle.Detail or LabelStyle.DetailValue or LabelStyle.QuotaAmount)
        {
            var value = Str(text.Value);
            Send(label, "setToolTip:", value);
            Send(label, "setAccessibilityLabel:", value);
            // Keep both ends of long model names and amounts, including their units.
            Send(label, "setLineBreakMode:", 5);
            double weight = text.Style == LabelStyle.QuotaAmount ? .23 : text.Style == LabelStyle.DetailValue ? .18 : 0;
            for (int size = text.Style == LabelStyle.QuotaAmount ? 24 : 13; size >= 11; --size)
            {
                Send(label, "setFont:", Font(size, weight));
                if (IntrinsicSize(label).X <= text.Bounds.Width) break;
            }
        }
    }

    private nint CreditButton(CreditLink link, Rect frame)
    {
        var row = View(Class("NSView"), frame);
        var title = Get(Class("NSTextField"), "labelWithString:", Str(""));
        Send(title, "setFont:", Font(14, .23));
        var value = Get(Class("NSTextField"), "labelWithString:", Str(""));
        Send(value, "setFont:", Font(12, .18));
        Send(value, "setAlignment:", 2);
        Send(value, "setLineBreakMode:", 5);
        var symbol = Get(Class("NSImage"), "imageWithSystemSymbolName:accessibilityDescription:",
            Str("chevron.right"), 0);
        var arrow = Get(Class("NSImageView"), "imageViewWithImage:", symbol);
        Frame(arrow, new(frame.Width - 13, (frame.Height - 16) / 2, 13, 16));
        foreach (var view in new[] { title, value, arrow })
        {
            Set(view, "setAccessibilityElement:", false);
            Send(row, "addSubview:", view);
        }

        // The frontmost view is the only keyboard, pointer and VoiceOver target.
        var button = Button(new Control(link.Bounds, "", Command.Credits));
        Set(button, "setBordered:", false);
        Frame(button, new(0, 0, frame.Width, frame.Height));
        Send(row, "addSubview:", button);
        UpdateCreditLink(row, link);
        return row;
    }

    private static void UpdateCreditLink(nint row, CreditLink link)
    {
        var children = Get(row, "subviews");
        var title = Get(children, "firstObject");
        var value = Get(children, "objectAtIndex:", 1);
        var arrow = Get(children, "objectAtIndex:", 2);
        var button = Get(children, "lastObject");
        var color = Get(Class("NSColor"), link.Enabled ? "systemBlueColor" : "disabledControlTextColor");
        Send(title, "setTextColor:", link.Enabled ? Get(Class("NSColor"), "labelColor") : color);
        Send(value, "setTextColor:", color);
        Send(arrow, "setContentTintColor:", color);
        Send(title, "setStringValue:", Str(link.Title));
        var size = IntrinsicSize(title);
        double width = Math.Ceiling(size.X);
        double available = link.Bounds.Width - width - 8 - 18;
        Send(value, "setStringValue:", Str(link.Value));
        if (link.CompactDate != null && IntrinsicSize(value).X > available)
            Send(value, "setStringValue:", Str(link.CompactDate));
        if (IntrinsicSize(value).X > available) Send(value, "setStringValue:", Str(link.ShortValue));
        if (IntrinsicSize(value).X > available) Send(value, "setStringValue:", Str(Text("查看详情", "View details")));
        var height = IntrinsicSize(value).Y;
        Frame(title, new(0, Math.Floor((link.Bounds.Height - size.Y) / 2), width, size.Y));
        Frame(value, new(width + 8, Math.Floor((link.Bounds.Height - height) / 2), available, height));
        DescribeButton(button, $"{link.Title} · {link.Value}");
        Set(button, "setEnabled:", link.Enabled);
    }

    private static void DescribeButton(nint button, string description)
    {
        var text = Str(description);
        Send(button, "setToolTip:", text);
        Send(button, "setAccessibilityLabel:", text);
    }

    // System padding varies with the macOS release. Keep regular controls
    // when they fit and use AppKit's small size for wider localized labels.
    internal static void FitControl(nint control, double width)
    {
        if (IntrinsicSize(control).X <= width) return;
        Send(control, "setControlSize:", 1);
        Send(control, "setFont:", Font(11, 0));
    }

    private static void FitSummary(nint button, Control summary)
    {
        Send(button, "setFont:", Font(13, .18));
        if (IntrinsicSize(button).X > summary.Bounds.Width) Send(button, "setFont:", Font(11, .18));
    }

    private nint Button(Control item, nint page = 0, int height = 0)
    {
        var symbol = item.SessionStates is { } states ? MenuActivityIcon.PanelImage(_host, states) :
            item.Symbol == null ? 0 : Get(Class("NSImage"),
            "imageWithSystemSymbolName:accessibilityDescription:", Str(item.Symbol), Str(item.Name));
        string method = item.Checked.HasValue ? "checkboxWithTitle:target:action:"
            : symbol != 0 ? "buttonWithImage:target:action:" : "buttonWithTitle:target:action:";
        nint button = item.PinArea is { } area
            ? NativePin.Create(page, area with { Y = height - area.Y - area.Height }, _target, symbol)
            : Get(Class("NSButton"), method, symbol != 0 ? symbol : Str(item.Name), _target, Sel("performAction:"));
        Send(button, "setTag:", (nint)item.Action);
        Set(button, "setEnabled:", item.Enabled);
        if (item.Checked is { } selected) Send(button, "setState:", selected ? 1 : 0);
        if (item.Selected)
        {
            Send(button, "setBezelColor:", Get(Class("NSColor"), "controlAccentColor"));
            DescribeButton(button, item.Name + Text("，已选择", ", selected"));
        }
        if (item.Action is Command.ToggleGemini or Command.ToggleThirdParty ||
            item is { Action: Command.GeneralSettings, Bounds.Width: > 200 })
        {
            Set(button, "setBordered:", false);
            Send(button, "setAlignment:", 0);
            FitSummary(button, item);
        }
        if (item.Action is Command.ChooseAgy or Command.AutomaticAgy or Command.RetryAgy)
            FitControl(button, item.Bounds.Width);
        if (symbol != 0)
        {
            Set(button, "setBordered:", false);
            DescribeButton(button, item.Name);
        }
        if (item.AccessibleName is { } name) DescribeButton(button, name);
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
