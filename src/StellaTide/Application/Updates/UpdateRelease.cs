namespace StellaTide.Application.Updates;

internal sealed record UpdateQuota(int Remaining, int Limit);

internal sealed record UpdateRelease(Version Version, string Notes, long Size, string Sha256, Uri DownloadUri)
{
    public UpdateQuota? Quota { get; init; }
}
