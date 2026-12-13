using System.IO;
using StellaTide.Application.Updates;

namespace StellaTide.Infrastructure.Updates;

internal sealed class DownloadedUpdate(string path) : IDownloadedUpdate
{
    public string ArchivePath => path;

    public void Dispose()
    {
        try
        {
            File.Delete(ArchivePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked temp file must not interrupt a successful installer handoff.
        }
    }
}
