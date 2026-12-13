namespace StellaTide.Application.Updates;

internal sealed record UpdateRelease(Version Version, string Notes, long Size, string Sha256, Uri DownloadUri);
