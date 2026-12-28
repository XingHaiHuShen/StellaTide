using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32.SafeHandles;

namespace StellaTide.Infrastructure.Windows;

internal static class WindowsTranscriptFile
{
    internal static FileStream Open(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.SequentialScan);
        try
        {
            // A directory or the leaf can be replaced after the metadata checks.
            // Reject a redirected handle before reading any transcript bytes.
            const string prefix = @"\\?\";
            var name = new char[prefix.Length + path.Length + 1];
            var count = GetFinalPathNameByHandle(stream.SafeFileHandle, name, (uint)name.Length, 0);
            ReadOnlySpan<char> resolved = name;
            if (count != name.Length - 1 || !resolved.StartsWith(prefix, StringComparison.Ordinal) ||
                !resolved.Slice(prefix.Length, path.Length).Equals(path, StringComparison.OrdinalIgnoreCase))
                throw new SecurityException();
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static void RequireSingleFile(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 1 /* FileStandardInfo */, out var info,
                Marshal.SizeOf<StandardInfo>()) || info.Links != 1 || info.DeletePending != 0 || info.Directory != 0 ||
            (File.GetAttributes(handle) & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new SecurityException();
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct StandardInfo
    {
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public byte DeletePending;
        [FieldOffset(21)] public byte Directory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] name, uint size, uint flags);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file, int informationClass, out StandardInfo info, int bufferSize);
}
