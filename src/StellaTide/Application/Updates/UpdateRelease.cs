namespace StellaTide.Application.Updates;

internal sealed record UpdateQuota(int Remaining, int Limit);

internal sealed record UpdateRelease(Version Version, string EnglishNotes, long Size, string Sha256, Uri DownloadUri)
{
    public string ChineseNotes { get; init; } = string.Empty;
    public UpdateQuota? Quota { get; init; }
}
