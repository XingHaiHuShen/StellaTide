using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace StellaTide.Infrastructure.Windows;

internal static class FileChangeStamp
{
    // NTFS updates ChangeTime even when a sync tool restores the original LastWriteTime.
    public static long Read(SafeFileHandle file) =>
        GetFileInformationByHandleEx(file, 0 /* FileBasicInfo */, out var info, Marshal.SizeOf<FileBasicInfo>())
            ? info.ChangeTime : 0;

    // Query only the open log. With no input buffer Windows requests USN_RECORD_V2.
    // A missing journal or an unsupported file system supplies no reusable revision.
    public static byte[]? ReadRevision(SafeFileHandle file)
    {
        const uint readFileUsnData = 0x000900EB;
        if (!DeviceIoControl(file, readFileUsnData, IntPtr.Zero, 0, out var record,
                Marshal.SizeOf<UsnRecord>(), out var returned, IntPtr.Zero) ||
            record.MajorVersion != 2 || record.Length is < 60 || record.Length > returned ||
            record.FileReference == 0 || record.Usn <= 0)
        {
            return null;
        }

        // Do not persist file identifiers, the parent directory or the record's name.
        Span<byte> revision = stackalloc byte[16];
        BitConverter.TryWriteBytes(revision, record.FileReference);
        BitConverter.TryWriteBytes(revision[8..], record.Usn);
        return SHA256.HashData(revision);
    }

    // Room for the variable-length name following the 60-byte fixed part.
    [StructLayout(LayoutKind.Explicit, Size = 1024)]
    private struct UsnRecord
    {
        [FieldOffset(0)] public uint Length;
        [FieldOffset(4)] public ushort MajorVersion;
        [FieldOffset(8)] public ulong FileReference;
        [FieldOffset(24)] public long Usn;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle file, uint controlCode, IntPtr input, int inputSize,
        out UsnRecord output, int outputSize, out int bytesReturned, IntPtr overlapped);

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
