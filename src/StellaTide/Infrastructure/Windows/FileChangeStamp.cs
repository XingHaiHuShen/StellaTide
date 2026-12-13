using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace StellaTide.Infrastructure.Windows;

internal static class FileChangeStamp
{
    // NTFS updates ChangeTime even when a sync tool restores the original LastWriteTime.
    public static long Read(SafeFileHandle file) =>
        GetFileInformationByHandleEx(file, 0 /* FileBasicInfo */, out var info, Marshal.SizeOf<FileBasicInfo>())
            ? info.ChangeTime : 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file, int informationClass, out FileBasicInfo info, int bufferSize);
}
