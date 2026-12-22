using System.Runtime.InteropServices;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Infrastructure.AppKit;

internal static class DownloadDestination
{
    private const string Runtime = "/usr/lib/libobjc.A.dylib";
    private const uint RenameExclusive = 0x4; // Darwin RENAME_EXCL
    private static readonly nint Foundation = Framework("Foundation");
    private static readonly nint CoreServices = Framework("CoreServices");

    [DllImport(Runtime, EntryPoint = "objc_msgSend")]
    private static extern byte SetValue(nint url, nint selector, nint value, nint key, nint error);

    [DllImport(Runtime, EntryPoint = "objc_msgSend")]
    private static extern byte GetValue(nint url, nint selector, out nint value, nint key, nint error);

    [DllImport("libc", EntryPoint = "renamex_np", ExactSpelling = true, SetLastError = true,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Rename([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);

    internal static string DownloadsFolder()
    {
        var pool = CreatePool();
        try
        {
            var manager = Get(Class("NSFileManager"), "defaultManager");
            // NSDownloadsDirectory in NSUserDomainMask. Don't enumerate the user's files.
            var urls = Get(manager, "URLsForDirectory:inDomains:", 15, 1);
            var path = Managed(Get(Get(urls, "firstObject"), "path"));
            return path is not null && Path.IsPathFullyQualified(path)
                ? path : throw new IOException("Downloads folder unavailable.");
        }
        finally
        {
            Send(pool, "drain");
        }
    }

    internal static void Commit(string temporary, string target, CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(temporary) || !Path.IsPathFullyQualified(target) ||
            Path.GetDirectoryName(temporary) != Path.GetDirectoryName(target) || temporary == target ||
            (File.GetAttributes(temporary) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            throw new IOException("Invalid download staging file.");
        }

        Quarantine(temporary);
        // Publish the same quarantined inode. No overwrite race or fallback to copying.
        cancellationToken.ThrowIfCancellationRequested();
        if (Rename(temporary, target, RenameExclusive) != 0)
            throw new IOException("Could not publish the download.", Marshal.GetLastPInvokeError());
    }

    internal static void Quarantine(string path) => CheckQuarantine(path, apply: true);
    internal static void RequireQuarantine(string path) => CheckQuarantine(path, apply: false);

    private static void CheckQuarantine(string path, bool apply)
    {
        // This runs on the downloader's worker thread, outside AppKit's event loop.
        var pool = CreatePool();
        try
        {
            var url = Get(Class("NSURL"), "fileURLWithPath:", Str(path));
            var key = Constant(Foundation, "NSURLQuarantinePropertiesKey");
            if (apply)
            {
                // Launch Services supplies the agent and timestamp. Never save signed CDN URLs.
                var properties = Get(Class("NSDictionary"), "dictionaryWithObject:forKey:",
                    Constant(CoreServices, "kLSQuarantineTypeWebDownload"), Constant(CoreServices, "kLSQuarantineTypeKey"));
                if (properties == 0 || SetValue(url, Sel("setResourceValue:forKey:error:"), properties, key, 0) == 0)
                    throw new IOException("Could not quarantine the download.");
            }

            // NSURL can report a successful write for an unsupported property. Read from disk.
            Send(url, "removeCachedResourceValueForKey:", key);
            if (GetValue(url, Sel("getResourceValue:forKey:error:"), out var saved, key, 0) == 0 ||
                !Flag(saved, "isKindOfClass:", Class("NSDictionary")) || Get(saved, "count") == 0)
            {
                throw new IOException("Could not verify download quarantine.");
            }
        }
        finally
        {
            Send(pool, "drain");
        }
    }

    // The update helper may need Foundation before a menu application exists.
    private static nint CreatePool() => Foundation != 0
        ? New("NSAutoreleasePool") : throw new IOException("Foundation unavailable.");

    private static nint Framework(string name) =>
        NativeLibrary.TryLoad($"/System/Library/Frameworks/{name}.framework/{name}", out var handle) ? handle : 0;

    private static nint Constant(nint framework, string name) =>
        framework != 0 && NativeLibrary.TryGetExport(framework, name, out var symbol) &&
        Marshal.ReadIntPtr(symbol) is var value && value != 0
            ? value : throw new IOException("Download quarantine unavailable.");
}
