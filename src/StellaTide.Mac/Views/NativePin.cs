using System.Runtime.InteropServices;
using StellaTide.Mac.Infrastructure.AppKit;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Views;

// The row tracks the pointer, but only its small NSButton can change the pin.
// Hide just the image so keyboard navigation and VoiceOver keep the same target.
internal static class NativePin
{
    private static readonly nint ButtonClass = NativeClass.Create("STQuotaPin", "NSButton", Register);
    private static nint _hovered;

    [StructLayout(LayoutKind.Sequential)]
    private struct Super(nint button)
    {
        internal nint Receiver = button;
        internal nint Parent = Class("NSButton");
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte Responder(nint self, nint command);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSendSuper")]
    private static extern byte BaseResponder(ref Super receiver, nint command);

    internal static nint Create(nint page, Rect area, nint target, nint image)
    {
        var button = View(ButtonClass, default);
        Send(button, "setTitle:", Str(""));
        Send(button, "setImage:", image);
        Send(button, "setImagePosition:", 0);
        Send(button, "setTarget:", target);
        Send(button, "setAction:", Sel("performAction:"));
        // MouseEnteredAndExited | ActiveInActiveApp. Rect is in page coordinates.
        TrackPointer(page, button, area, 0x41);
        return button;
    }

    internal static void Clear() => _hovered = 0;

    private static void Register(nint cls)
    {
        NativeClass.Bind<NativeClass.ActionMethod>(cls, "mouseEntered:", (button, _, _) =>
        {
            _hovered = button;
            Send(button, "setImagePosition:", 1);
        }, "v@:@");
        NativeClass.Bind<NativeClass.ActionMethod>(cls, "mouseExited:", (button, _, _) =>
        {
            if (_hovered == button) _hovered = 0;
            if (Get(Get(button, "window"), "firstResponder") != button) Send(button, "setImagePosition:", 0);
        }, "v@:@");
        void Focus(string name, bool focused) =>
            NativeClass.Bind<Responder>(cls, name, (button, selector) =>
            {
                var receiver = new Super(button);
                byte accepted = BaseResponder(ref receiver, selector);
                if (accepted != 0) Send(button, "setImagePosition:", focused || _hovered == button ? 1 : 0);
                return accepted;
            }, "B@:");
        Focus("becomeFirstResponder", true);
        Focus("resignFirstResponder", false);
    }
}
