using System.Runtime.InteropServices;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Infrastructure.AppKit;

// Render an ordinary status-button NSImage. This leaves title positioning,
// hit testing and the popover anchor entirely with AppKit.
internal static class ActivityImage
{
    private const string Runtime = "/usr/lib/libobjc.A.dylib";
    private const string Message = "objc_msgSend";
    private const int Scale = 2;

    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint Bitmap(nint id, nint selector, nint planes, nint width, nint height,
        nint bits, nint samples, byte alpha, byte planar, nint space, nint rowBytes, nint pixelBits);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint ImageOfSize(nint id, nint selector, Pair size);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern nint Rgba(nint id, nint selector, double red, double green, double blue, double alpha);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern Pair Measure(nint id, nint selector, nint attributes);
    [DllImport(Runtime, EntryPoint = Message)]
    private static extern void Draw(nint id, nint selector, Pair point, nint attributes);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CGContextClearRect(nint context, Rect bounds);

    // The menu bar can have a different appearance from the popover.
    internal static bool Dark(nint view) =>
        Managed(Get(Get(view, "effectiveAppearance"), "name"))?.Contains("Dark", StringComparison.Ordinal) == true;

    internal static nint Color(int rgb, double opacity = 1) =>
        Rgba(Class("NSColor"), Sel("colorWithSRGBRed:green:blue:alpha:"),
            (rgb >> 16) / 255d, ((rgb >> 8) & 255) / 255d, (rgb & 255) / 255d, opacity);

    // Draw at Retina resolution even when the button has no window yet.
    // The caller owns the returned image. All drawing takes place on the main thread.
    internal static nint Create(int size, Action draw)
    {
        int pixels = size * Scale;
        var bitmap = Get(Bitmap(Get(Class("NSBitmapImageRep"), "alloc"),
            Sel("initWithBitmapDataPlanes:pixelsWide:pixelsHigh:bitsPerSample:samplesPerPixel:hasAlpha:isPlanar:colorSpaceName:bytesPerRow:bitsPerPixel:"),
            0, pixels, pixels, 8, 4, 1, 0, Str("NSDeviceRGBColorSpace"), 0, 0), "autorelease");
        if (bitmap == 0) throw new InvalidOperationException("Activity bitmap unavailable.");
        var graphics = Class("NSGraphicsContext");
        var context = Get(graphics, "graphicsContextWithBitmapImageRep:", bitmap);
        if (context == 0) throw new InvalidOperationException("Activity drawing context unavailable.");
        Send(graphics, "saveGraphicsState");
        try
        {
            Send(graphics, "setCurrentContext:", context);
            CGContextClearRect(Get(context, "CGContext"), new Rect(0, 0, pixels, pixels));
            var transform = Get(Class("NSAffineTransform"), "transform");
            Real(transform, "scaleBy:", Scale);
            Send(transform, "concat");
            draw();
        }
        finally
        {
            Send(graphics, "restoreGraphicsState");
        }
        SetPair(bitmap, "setSize:", size, size);
        var image = ImageOfSize(Get(Class("NSImage"), "alloc"), Sel("initWithSize:"), new Pair(size, size));
        if (image == 0) throw new InvalidOperationException("Activity image unavailable.");
        Send(image, "addRepresentation:", bitmap);
        return image;
    }

    internal static void DrawNumber(string number, int size, nint color)
    {
        var text = Str(number);
        var attributes = Get(Class("NSMutableDictionary"), "dictionary");
        Send(attributes, "setObject:forKey:", color, Str("NSColor"));
        Send(attributes, "setObject:forKey:", Font(12, .3), Str("NSFont"));
        var measured = Measure(text, Sel("sizeWithAttributes:"), attributes);
        if (measured.X > size - 2)
        {
            Send(attributes, "setObject:forKey:", Font(12 * (size - 2) / measured.X, .3), Str("NSFont"));
            measured = Measure(text, Sel("sizeWithAttributes:"), attributes);
        }
        Draw(text, Sel("drawAtPoint:withAttributes:"), new Pair((size - measured.X) / 2, (size - measured.Y) / 2), attributes);
    }
}
