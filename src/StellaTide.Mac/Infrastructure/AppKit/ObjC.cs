using System.Runtime.InteropServices;

namespace StellaTide.Mac.Infrastructure.AppKit;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct Pair(double X, double Y);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct Rect(double X, double Y, double Width, double Height);

// Only public runtime and Cocoa selectors. arm64 passes CGFloat and homogeneous
// floating point aggregates in FP registers. Never send a CGRect as a pointer
// or use a variadic P/Invoke for objc_msgSend.
internal static class ObjC
{
    private const string Runtime = "/usr/lib/libobjc.A.dylib";
    private const string Message = "objc_msgSend";

    [DllImport(Runtime, EntryPoint = "objc_getClass", ExactSpelling = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern nint GetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Runtime, EntryPoint = "sel_registerName", ExactSpelling = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    internal static extern nint Sel([MarshalAs(UnmanagedType.LPUTF8Str)] string selector);
    [DllImport(Runtime, EntryPoint = "objc_allocateClassPair", ExactSpelling = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    internal static extern nint AllocateClass(nint parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nuint extra);
    [DllImport(Runtime, EntryPoint = "objc_registerClassPair", ExactSpelling = true)]
    internal static extern void RegisterClass(nint cls);
    [DllImport(Runtime, EntryPoint = "class_addMethod", ExactSpelling = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    internal static extern byte AddMethod(nint cls, nint selector, nint impl, [MarshalAs(UnmanagedType.LPUTF8Str)] string encoding);

    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint Read(nint id, nint sel);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint Read(nint id, nint sel, nint a);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint Read(nint id, nint sel, nint a, nint b);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint Read(nint id, nint sel, nint a, nint b, nint c);
    [DllImport(Runtime, EntryPoint = Message, ExactSpelling = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern nint StringValue(nint id, nint sel, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint Bytes(nint id, nint sel, [In] byte[] bytes, nuint count);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern byte Test(nint id, nint sel);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern byte Test(nint id, nint sel, nint a);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern byte Test(nint id, nint sel, Rect rect);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint Read(nint id, nint sel, Rect frame);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint Read(nint id, nint sel, Rect frame, byte pullsDown);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint Read(nint id, nint sel, Rect area, nuint options, nint owner, nint userInfo);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern Pair ReadPair(nint id, nint sel);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern Rect ReadRect(nint id, nint sel);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern Pair ConvertPoint(nint id, nint sel, Pair point, nint view);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint Read(nint id, nint sel, Rect frame, double rx, double ry);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint Read(nint id, nint sel, double a);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint Read(nint id, nint sel, double a, double b);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern void Write(nint id, nint sel);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern void Write(nint id, nint sel, nint a);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern void Write(nint id, nint sel, nint a, nint b);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern void WriteBool(nint id, nint sel, byte value);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern void WriteReal(nint id, nint sel, double value);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern void Write(nint id, nint sel, Rect value);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern void Write(nint id, nint sel, Pair value);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern void Show(nint id, nint sel, Rect bounds, nint view, nuint edge);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern void Post(nint id, nint sel, nint method, nint arg, byte wait);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern void Observe(nint id, nint sel, nint target, nint method, nint name, nint source);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint Schedule(nint id, nint sel, double seconds, nint target, nint method, nint info, byte repeat);

    internal static nint Class(string name) => GetClass(name) is var cls && cls != 0
        ? cls : throw new InvalidOperationException("Missing AppKit class.");
    internal static nint Get(nint id, string method) => Read(id, Sel(method));
    internal static nint Get(nint id, string method, nint a) => Read(id, Sel(method), a);
    internal static nint Get(nint id, string method, nint a, nint b) => Read(id, Sel(method), a, b);
    internal static nint Get(nint id, string method, nint a, nint b, nint c) => Read(id, Sel(method), a, b, c);
    internal static bool Flag(nint id, string method) => Test(id, Sel(method)) != 0;
    internal static bool Flag(nint id, string method, nint a) => Test(id, Sel(method), a) != 0;
    internal static void Send(nint id, string method) => Write(id, Sel(method));
    internal static void Send(nint id, string method, nint a) => Write(id, Sel(method), a);
    internal static void Send(nint id, string method, nint a, nint b) => Write(id, Sel(method), a, b);
    internal static void Set(nint id, string method, bool value) => WriteBool(id, Sel(method), (byte)(value ? 1 : 0));
    internal static void Real(nint id, string method, double value) => WriteReal(id, Sel(method), value);
    internal static void Frame(nint id, Rect rect) => Write(id, Sel("setFrame:"), rect);
    internal static Rect GetRect(nint id, string method) => ReadRect(id, Sel(method));
    internal static void Reveal(nint view) =>
        Test(view, Sel("scrollRectToVisible:"), GetRect(view, "bounds"));
    internal static bool HighContrast(nint view) =>
        Managed(Get(Get(view, "effectiveAppearance"), "name"))?.Contains("HighContrast", StringComparison.Ordinal) == true;
    internal static void SetPair(nint id, string method, double x, double y) => Write(id, Sel(method), new Pair(x, y));

    internal static nint Str(string value) => StringValue(Class("NSString"), Sel("stringWithUTF8String:"), value);
    internal static string? Managed(nint value) =>
        value == 0 ? null : Marshal.PtrToStringUTF8(Get(value, "UTF8String"));
    internal static nint New(string name) => Get(Class(name), "new");
    internal static nint View(nint cls, Rect frame) =>
        Get(Read(Get(cls, "alloc"), Sel("initWithFrame:"), frame), "autorelease");
    internal static nint PopUpButton(Rect frame) =>
        Get(Read(Get(Class("NSPopUpButton"), "alloc"), Sel("initWithFrame:pullsDown:"), frame, 0), "autorelease");
    internal static Pair IntrinsicSize(nint view) => ReadPair(view, Sel("intrinsicContentSize"));
    internal static Pair MousePosition(nint view, nint mouseEvent) =>
        ConvertPoint(view, Sel("convertPoint:fromView:"), ReadPair(mouseEvent, Sel("locationInWindow")), 0);

    // MouseEnteredAndExited | MouseMoved | ActiveInActiveApp | InVisibleRect.
    // AppKit keeps the area in sync with the view as the popover resizes.
    internal static void TrackPointer(nint view) => TrackPointer(view, view, default, 0x243);

    internal static void TrackPointer(nint view, nint owner, Rect bounds, nuint options)
    {
        var area = Read(Get(Class("NSTrackingArea"), "alloc"), Sel("initWithRect:options:owner:userInfo:"),
            bounds, options, owner, 0);
        Send(view, "addTrackingArea:", area);
        Send(area, "release");
    }

    internal static nint Font(double size, double weight) =>
        Read(Class("NSFont"), Sel("systemFontOfSize:weight:"), size, weight);
    internal static nint Rounded(Rect rect, double radius) =>
        Read(Class("NSBezierPath"), Sel("bezierPathWithRoundedRect:xRadius:yRadius:"), rect, radius, radius);
    internal static nint Image(byte[] png)
    {
        var data = Bytes(Class("NSData"), Sel("dataWithBytes:length:"), png, (nuint)png.Length);
        return Get(Get(Class("NSImage"), "alloc"), "initWithData:", data);
    }

    internal static nint StatusItem(nint bar) => Read(bar, Sel("statusItemWithLength:"), -1d);
    internal static void ShowPopover(nint popover, nint button) =>
        Show(popover, Sel("showRelativeToRect:ofView:preferredEdge:"), default, button,
            Flag(button, "isFlipped") ? 3u : 1u);

    internal static void ObserveWake(nint center, nint target, nint appKit) =>
        Observe(center, Sel("addObserver:selector:name:object:"), target, Sel("wake:"),
            Marshal.ReadIntPtr(NativeLibrary.GetExport(appKit, "NSWorkspaceDidWakeNotification")), 0);

    internal static void ObserveClock(nint center, nint target) =>
        Observe(center, Sel("addObserver:selector:name:object:"), target, Sel("clockChanged:"),
            Str("NSSystemClockDidChangeNotification"), 0);

    internal static void ObserveScreens(nint center, nint target) =>
        Observe(center, Sel("addObserver:selector:name:object:"), target, Sel("screensChanged:"),
            Str("NSApplicationDidChangeScreenParametersNotification"), 0);

    internal static void ObserveLocale(nint center, nint target)
    {
        // Foundation may use a Core Foundation notification name internally.
        var foundation = NativeLibrary.Load("/System/Library/Frameworks/Foundation.framework/Foundation");
        try
        {
            var name = Marshal.ReadIntPtr(NativeLibrary.GetExport(foundation, "NSCurrentLocaleDidChangeNotification"));
            Observe(center, Sel("addObserver:selector:name:object:"), target, Sel("localeChanged:"), name, 0);
        }
        finally { NativeLibrary.Free(foundation); }
    }

    internal static void ObserveAppearance(nint view, nint target) =>
        Observe(view, Sel("addObserver:forKeyPath:options:context:"), target, Str("effectiveAppearance"), 0, 0);

    internal static void ObserveDisplayOptions(nint center, nint target) =>
        Observe(center, Sel("addObserver:selector:name:object:"), target, Sel("displayOptions:"),
            Str("NSWorkspaceAccessibilityDisplayOptionsDidChangeNotification"), 0);

    internal static nint ScheduleTick(nint target, string callback = "tick:", double seconds = 30) =>
        Schedule(Class("NSTimer"), Sel("scheduledTimerWithTimeInterval:target:selector:userInfo:repeats:"),
            seconds, target, Sel(callback), 0, 1);

    internal static void ScheduleRelaunchCheck(nint target) =>
        Schedule(Class("NSTimer"), Sel("scheduledTimerWithTimeInterval:target:selector:userInfo:repeats:"),
            1.5, target, Sel("confirmRelaunch:"), 0, 0);

    internal static void OnMainThread(nint target, string callback = "refreshView:")
    {
        // .NET worker threads do not inherit AppKit's event-loop pool.
        var pool = New("NSAutoreleasePool");
        try
        {
            Post(target, Sel("performSelectorOnMainThread:withObject:waitUntilDone:"), Sel(callback), 0, 0);
        }
        finally
        {
            Send(pool, "drain");
        }
    }
}
