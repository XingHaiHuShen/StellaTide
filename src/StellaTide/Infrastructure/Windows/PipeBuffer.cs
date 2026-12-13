using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace StellaTide.Infrastructure.Windows;

internal static class PipeBuffer
{
    public static MemoryStream Snapshot(SafePipeHandle pipe, int capacity)
    {
        var buffer = new byte[capacity];
        var available = PeekNamedPipe(pipe, buffer, buffer.Length, out var read, IntPtr.Zero, IntPtr.Zero);
        return new MemoryStream(buffer, 0, available ? read : 0, writable: false);
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekNamedPipe(SafePipeHandle pipe, [Out] byte[] buffer, int size,
        out int read, IntPtr totalAvailable, IntPtr bytesLeft);
}
