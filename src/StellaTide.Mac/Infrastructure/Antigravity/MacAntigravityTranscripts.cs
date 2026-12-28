using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Infrastructure.Antigravity;

internal static class MacAntigravityTranscripts
{
    internal static AntigravityTranscriptReader Create(string? userHome = null) =>
        new(userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolderOption.DoNotVerify),
            MacActivityFiles.OpenRollout, Inspect, MacActivityDirectory.CheckPath);

    private static AntigravityTranscriptReader.Stamp Inspect(FileStream stream)
    {
        var info = DarwinFile.Stat(stream.SafeFileHandle);
        if (!MacActivityFiles.IsRegularUserFile(info)) throw new IOException("Unsafe transcript file.");
        return new((uint)info.Device, info.Inode, 0, info.ChangeSeconds, info.ChangeNanoseconds);
    }
}
