using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32.SafeHandles;

namespace StellaTide.Infrastructure.Windows;

// FILE_ID_INFO identifies a file on its volume even when a parent directory
// is renamed. It does not require an enabled NTFS change journal.
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct WindowsFileIdentity(ulong Volume, ulong IdLow, ulong IdHigh)
{
    internal static WindowsFileIdentity Read(SafeFileHandle file) => TryRead(file) ?? throw new SecurityException();

    internal static WindowsFileIdentity? TryRead(SafeFileHandle file) =>
        GetFileInformationByHandleEx(file, 18 /* FileIdInfo */, out var identity, Marshal.SizeOf<WindowsFileIdentity>()) &&
        (identity.IdLow | identity.IdHigh) != 0 ? identity : null;

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file, int informationClass, out WindowsFileIdentity identity, int bufferSize);
}
