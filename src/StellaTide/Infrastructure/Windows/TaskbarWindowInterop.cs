using System.Drawing;
using System.Runtime.InteropServices;

namespace StellaTide.Infrastructure.Windows;

internal readonly record struct TaskbarLabelPlacement(Rectangle Bounds, bool Stacked);

public static class TaskbarWindowInterop
{
    private const int GwlExStyle = -20;
    private const long WsExTopmost = 0x00000008L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;
    private const uint GaRoot = 2;
    private const uint GwHwndPrev = 3;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private static readonly IntPtr HwndTopmost = new(-1);

    public static void ConfigureAsTaskbarOverlay(IntPtr windowHandle)
    {
        var extendedStyle = GetWindowLongPtr(windowHandle, GwlExStyle).ToInt64();
        SetWindowLongPtr(
            windowHandle,
            GwlExStyle,
            new IntPtr(extendedStyle | WsExToolWindow | WsExNoActivate));
    }

    internal static IntPtr PrimaryTaskbar => FindWindow("Shell_TrayWnd", null);

    internal static TaskbarLabelPlacement GetPlacement(
        IntPtr windowHandle,
        IntPtr taskbar,
        double logicalWidth,
        double logicalHeight,
        double minimumRowHeight)
    {
        if (taskbar == IntPtr.Zero || !GetWindowRect(taskbar, out var taskbarRect))
        {
            return default;
        }

        var tray = FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        var bar = taskbarRect.ToRectangle();
        Rectangle? notification = tray != IntPtr.Zero && GetWindowRect(tray, out var trayRect)
            ? trayRect.ToRectangle()
            : null;

        // GetWindowRect and SetWindowPos use the caller's coordinates. Explorer
        // can have a different DPI from the WPF window that owns this thread.
        return LabelBounds(logicalWidth, logicalHeight, GetDpiForWindow(windowHandle), bar, notification,
            System.Windows.Forms.Screen.PrimaryScreen?.Bounds, minimumRowHeight);
    }

    internal static bool PositionLabel(IntPtr windowHandle, IntPtr taskbar, Rectangle bounds)
    {
        var insertAfter = IntPtr.Zero;
        var flags = SwpNoActivate | SwpNoOwnerZOrder | SwpNoZOrder;
        var hit = WindowFromPoint(new NativePoint
        {
            X = bounds.Left + bounds.Width / 2,
            Y = bounds.Top + bounds.Height / 2
        });
        if (GetAncestor(hit, GaRoot) == taskbar &&
            (GetWindowLongPtr(taskbar, GwlExStyle).ToInt64() & WsExTopmost) != 0)
        {
            // Explorer raised the taskbar. Insert just above it, below any open menus.
            var previous = GetWindow(taskbar, GwHwndPrev);
            if (previous != windowHandle)
            {
                insertAfter = previous == IntPtr.Zero ? HwndTopmost : previous;
                flags &= ~SwpNoZOrder;
            }
        }

        return SetWindowPos(
            windowHandle,
            insertAfter,
            bounds.Left,
            bounds.Top,
            bounds.Width,
            bounds.Height,
            flags);
    }

    internal static TaskbarLabelPlacement LabelBounds(double logicalWidth, double logicalHeight, uint windowDpi,
        Rectangle taskbar, Rectangle? tray, Rectangle? primaryScreen = null, double minimumRowHeight = 16)
    {
        if (taskbar.Width <= 0 || taskbar.Height <= 0) return default;
        var scale = windowDpi > 0 ? windowDpi / 96d : 1d;
        var width = (int)Math.Round(logicalWidth * scale);
        var height = (int)Math.Round(logicalHeight * scale);
        if (taskbar.Width >= taskbar.Height)
        {
            // A short bar can give up the space above and below the row, but not its content.
            height = Math.Min(height, taskbar.Height);
            if (height < Math.Ceiling(minimumRowHeight * scale)) return default;
            var trayLeft = tray?.Left ?? taskbar.Right - 240;
            var top = taskbar.Top + (taskbar.Height - height) / 2;
            return Contained(new Rectangle(trayLeft - width, top, width, height), false);
        }

        // On a vertical taskbar, wait for a usable tray position.
        // The 16 DIP icon needs 8 DIP of padding and 4 DIP of outer clearance.
        if (tray is not { Width: > 0, Height: > 0 } area ||
            !area.IntersectsWith(taskbar) || taskbar.Width < 28 * scale)
            return default;
        var stacked = width > taskbar.Width;
        if (stacked)
        {
            width = Math.Min((int)Math.Round(50 * scale), taskbar.Width - (int)Math.Round(4 * scale));
            height = (int)Math.Round(60 * scale);
        }
        var left = taskbar.Left + (taskbar.Width - width) / 2;
        return Contained(new Rectangle(left, area.Top - height, width, height), stacked);

        // An auto-hiding taskbar can slide onto an adjacent monitor.
        TaskbarLabelPlacement Contained(Rectangle bounds, bool stack) =>
            taskbar.Contains(bounds) && primaryScreen?.Contains(bounds) != false
                ? new(bounds, stack)
                : default;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(
        IntPtr parent,
        IntPtr childAfter,
        string className,
        string? windowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rectangle);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr newValue);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr window,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public readonly Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }
}
