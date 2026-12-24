using System.Runtime.InteropServices;
using StellaTide.Application;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Mac.Views;
using StellaTide.Views.Controls;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Tests;

public sealed class MenuActivityIconTests
{
    [Fact]
    public void MacUsesTheWindowsPositionsInAnUprightEighteenPointImage()
    {
        for (int count = 1; count <= 25; ++count)
        {
            foreach (var dot in TaskbarActivityLayout.Create(count))
            {
                var bounds = MenuActivityIcon.Bounds(dot);
                Assert.Equal(dot.Diameter, bounds.Width);
                Assert.Equal(dot.Diameter, bounds.Height);
                Assert.Equal(dot.Position.X, bounds.X + bounds.Width / 2 - 1, 6);
                Assert.Equal(dot.Position.Y, 17 - bounds.Y - bounds.Height / 2, 6);
                Assert.InRange(bounds.X, 1, 17 - bounds.Width);
                Assert.InRange(bounds.Y, 1, 17 - bounds.Height);
            }
        }
        var three = TaskbarActivityLayout.Create(3).Select(MenuActivityIcon.Bounds).ToArray();
        Assert.True(three[0].Y > three[1].Y);
        Assert.True(three[1].X > three[0].X);
        Assert.True(three[0].X > three[2].X);
    }

    [Fact]
    public void MacWaveUsesTheWindowsSineEasingAndPeriod()
    {
        Assert.Equal(1, MenuActivityIcon.Opacity(0, 0, 2), 6);
        Assert.Equal(.5, MenuActivityIcon.Opacity(0, 1, 2), 6);
        Assert.Equal(.75, MenuActivityIcon.Opacity(525, 0, 2), 6);
        Assert.Equal(.5, MenuActivityIcon.Opacity(1050, 0, 2), 6);
        Assert.Equal(1, MenuActivityIcon.Opacity(1050, 1, 2), 6);
        Assert.Equal(1, MenuActivityIcon.Opacity(2100, 0, 2), 6);
    }
}

// Run from --check-popover, on the main AppKit thread.
internal static class MenuActivityIconCheck
{
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern Pair ReadSize(nint image, nint selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern nint After(nint cls, nint selector, double seconds);

    internal static void Run(nint button)
    {
        using var icon = new MenuActivityIcon(button);
        var idle = Get(button, "image");
        Assert.True(Flag(idle, "isTemplate"));
        Send(button, "setTitle:", Str("75%"));
        CodexSessionActivity[] rows = Enumerable.Range(0, 100)
            .Select(i => new CodexSessionActivity($"fixture-{i}", "a", CodexTurnStatus.WaitingForApproval)).ToArray();
        foreach (var count in new[] { 1, 3, 9, 25, 26, 100 })
        {
            icon.Update(rows[..count]);
            var image = Get(button, "image");
            Assert.NotEqual(idle, image);
            Assert.False(Flag(image, "isTemplate"));
            Assert.Equal(new Pair(18, 18), ReadSize(image, Sel("size")));
            Assert.Equal("75%", Managed(Get(button, "title")));
            var bitmap = Get(Get(image, "representations"), "firstObject");
            Assert.Equal(36, (int)Get(bitmap, "pixelsWide"));
            Assert.Equal(36, (int)Get(bitmap, "pixelsHigh"));
            int stride = (int)Get(bitmap, "bytesPerRow");
            var bytes = new byte[36 * stride];
            Marshal.Copy(Get(bitmap, "bitmapData"), bytes, 0, bytes.Length);
            Assert.Contains(bytes, b => b > 128);
            Assert.All(bytes.Take(36 * 4), b => Assert.Equal((byte)0, b));
            icon.Update([]);
            Assert.Equal(idle, Get(button, "image"));
        }
        rows[0] = rows[0] with { Status = CodexTurnStatus.Running };
        icon.Update(rows[..1]);
        var start = Get(Get(button, "image"), "retain");
        Send(Get(Class("NSRunLoop"), "currentRunLoop"), "runUntilDate:",
            After(Class("NSDate"), Sel("dateWithTimeIntervalSinceNow:"), .15));
        if (!Flag(Get(Class("NSWorkspace"), "sharedWorkspace"), "accessibilityDisplayShouldReduceMotion"))
            Assert.NotEqual(start, Get(button, "image"));
        Send(start, "release");
        icon.Update(rows[..25]);
        icon.Update(rows[..26]);
        icon.Update([]);
        Assert.Equal(idle, Get(button, "image"));
    }
}
