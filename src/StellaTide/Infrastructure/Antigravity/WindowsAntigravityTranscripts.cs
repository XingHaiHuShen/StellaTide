using System.IO;
using StellaTide.Infrastructure.Windows;

namespace StellaTide.Infrastructure.Antigravity;

internal static class WindowsAntigravityTranscripts
{
    internal static AntigravityTranscriptReader Create(string? userHome = null) =>
        new(userHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolderOption.DoNotVerify),
            WindowsTranscriptFile.Open, Inspect);

    private static AntigravityTranscriptReader.Stamp Inspect(FileStream stream)
    {
        var handle = stream.SafeFileHandle;
        WindowsTranscriptFile.RequireSingleFile(handle);
        var id = WindowsFileIdentity.Read(handle);
        return new(id.Volume, id.IdLow, id.IdHigh, FileChangeStamp.Read(handle));
    }
}
