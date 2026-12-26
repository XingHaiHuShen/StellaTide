using Microsoft.Win32.SafeHandles;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Infrastructure;

internal static class MacActivityFiles
{
    internal static FileStream OpenConfiguration(string path) => OpenRead(path);
    internal static FileStream OpenRollout(string path) => OpenRead(path, bufferSize: 1);
    internal static FileStream OpenReminder(string path) => OpenRead(path, requirePrivate: true);

    internal static bool IsRegularUserFile(DarwinFile.StatData info) =>
        (info.Mode & 0xf000) == 0x8000 && info.Links == 1 && info.Uid == DarwinFile.CurrentUid &&
        (info.Mode & 0x12) == 0;

    private static FileStream OpenRead(string path, bool requirePrivate = false, int bufferSize = 4096)
    {
        if (!OperatingSystem.IsMacOS()) return File.OpenRead(path);
        // Darwin O_NOFOLLOW_ANY | O_CLOEXEC | O_NONBLOCK. Check the opened file itself:
        // a link or FIFO can replace a regular file after directory enumeration.
        int fd = DarwinFile.Open(path, 0x20000000 | 0x01000000 | 0x4);
        if (fd < 0) throw new IOException("Cannot open activity file.");
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            var info = DarwinFile.Stat(handle);
            if (!IsRegularUserFile(info) || requirePrivate && (info.Mode & 0xfff) != 0x180) // 0600
                throw new IOException("Unexpected activity file type, owner or permissions.");
            return new FileStream(handle, FileAccess.Read, bufferSize);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }
}
