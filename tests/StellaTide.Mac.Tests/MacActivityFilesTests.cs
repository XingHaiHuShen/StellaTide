using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using StellaTide.Application;
using StellaTide.Infrastructure.Settings;
using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Tests;

public sealed class MacActivityFilesTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("stellatide-activity-files-");
    private string Home => MacBundleVerifierCheck.PhysicalPath(_temp.FullName);

    [Fact]
    public void RegularFilesAreReadThroughTheCheckedHandle()
    {
        var path = Path.Combine(Home, "activity-reminders.json");
        var store = new ActivityReminderStore(path, MacActivityFiles.OpenReminder);
        var result = new ActivityReminder("session", "turn", CodexTurnStatus.Completed, 42);
        store.Save([result]);
        Assert.Equal(result, Assert.Single(store.Load()));
        using var stream = MacActivityFiles.OpenRollout(path);
        Assert.False(stream.CanWrite);
        Assert.Equal((int)'[', stream.ReadByte());
    }

    [DllImport("libc", EntryPoint = "mkfifo", ExactSpelling = true, BestFitMapping = false,
        ThrowOnUnmappableChar = true)]
    private static extern int MakeFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, ushort mode);

    [DarwinFact]
    [SupportedOSPlatform("macos")]
    public async Task FifoWithoutAWriterCannotBlockOrBeReplacedByAnActivityCheck()
    {
        string path = Path.Combine(Home, "activity-reminders.json");
        Assert.Equal(0, MakeFifo(path, 0x180)); // 0600
        await Task.Run(() =>
        {
            Assert.Throws<IOException>(() => MacActivityFiles.OpenConfiguration(path).Dispose());
            Assert.Throws<IOException>(() => MacActivityFiles.OpenRollout(path).Dispose());
            var store = new ActivityReminderStore(path, MacActivityFiles.OpenReminder);
            Assert.Empty(store.Load());
            store.Save([]);
            Assert.Equal(0x1000, DarwinFile.LStat(path).Mode & 0xf000);
        }).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [DarwinFact]
    [SupportedOSPlatform("macos")]
    public void ALinkAtAnyLevelOrNewlySharedReminderIsRejectedAtOpenTime()
    {
        var file = Path.Combine(Home, "original.json");
        File.WriteAllText(file, "[]");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(file, mode);
        var link = Path.Combine(Home, "link.json");
        var folder = Path.Combine(Home, "linked");
        File.CreateSymbolicLink(link, file);
        Directory.CreateSymbolicLink(folder, Home);
        Assert.Throws<IOException>(() => MacActivityFiles.OpenReminder(link).Dispose());
        Assert.Throws<IOException>(() => MacActivityFiles.OpenRollout(Path.Combine(folder, "original.json")).Dispose());
        File.SetUnixFileMode(file, mode | UnixFileMode.GroupRead);
        Assert.Throws<IOException>(() => MacActivityFiles.OpenReminder(file).Dispose());
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
