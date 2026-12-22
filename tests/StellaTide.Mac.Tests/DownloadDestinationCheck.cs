using System.Runtime.InteropServices;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Tests;

internal static class DownloadDestinationCheck
{
    // Independently verify the on-disk attribute's presence without reading its payload.
    [DllImport("libc", EntryPoint = "getxattr", ExactSpelling = true, BestFitMapping = false,
        ThrowOnUnmappableChar = true)]
    private static extern nint GetAttribute([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint buffer, nuint size, uint position, int options);

    internal static void Run() => Task.Run(Check).GetAwaiter().GetResult();

    private static void Check()
    {
        Assert.True(Path.IsPathFullyQualified(DownloadDestination.DownloadsFolder()));
        var folder = Directory.CreateTempSubdirectory("stellatide-download-");
        string source = Path.Combine(folder.FullName, ".synthetic.part");
        string existing = Path.Combine(folder.FullName, "existing.zip");
        string target = Path.Combine(folder.FullName, "星汐 preview.zip");
        string link = Path.Combine(folder.FullName, ".link.part");
        try
        {
            File.WriteAllText(source, "verified");
            File.WriteAllText(existing, "original");
            File.CreateSymbolicLink(link, existing);
            Assert.Throws<IOException>(() => DownloadDestination.Commit(link, target, CancellationToken.None));
            Assert.False(File.Exists(target));

            var conflict = Assert.Throws<IOException>(() => DownloadDestination.Commit(source, existing, CancellationToken.None));
            Assert.Equal(17, conflict.HResult); // Darwin EEXIST
            Assert.Equal("original", File.ReadAllText(existing));
            Assert.Equal("verified", File.ReadAllText(source));
            Assert.True(GetAttribute(source, "com.apple.quarantine", 0, 0, 0, 0) > 0);

            Assert.Throws<OperationCanceledException>(() => DownloadDestination.Commit(source, target, new(true)));
            Assert.False(File.Exists(target));
            Assert.True(File.Exists(source));
            DownloadDestination.Commit(source, target, CancellationToken.None);
            Assert.False(File.Exists(source));
            Assert.Equal("verified", File.ReadAllText(target));
            Assert.True(GetAttribute(target, "com.apple.quarantine", 0, 0, 0, 0) > 0);
            Console.WriteLine("Verified download quarantine and exclusive rename on macOS.");
        }
        finally
        {
            File.Delete(link);
            File.Delete(source);
            File.Delete(target);
            File.Delete(existing);
            folder.Delete();
        }
    }
}
