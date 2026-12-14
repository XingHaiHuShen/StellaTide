namespace StellaTide.Application.Updates;

internal interface IUpdateSource
{
    string Name { get; }

    Task<UpdateRelease> GetLatestAsync(CancellationToken cancellationToken);

    // The caller owns the verified package until handoff or shutdown.
    Task<IDownloadedUpdate> DownloadAsync(
        UpdateRelease release, IProgress<long> bytesReceived, CancellationToken cancellationToken);
}

// Authentication belongs to the metadata request only. DownloadAsync never takes credentials.
internal interface IPersonalUpdateSource : IUpdateSource
{
    Task<UpdateRelease> GetPersonalLatestAsync(string token, CancellationToken cancellationToken);
}

internal enum UpdateQueryFailure
{
    InvalidToken,
    Unverified,
    RateLimited,
    Denied,
    Unreadable,
    SaveFailed,
    Unavailable,
    Busy,
    Cancelled
}

internal sealed record UpdateProblem(UpdateQueryFailure Failure, DateTimeOffset? RetryAt = null);

internal sealed class UpdateQueryException(UpdateQueryFailure failure, DateTimeOffset? retryAt = null)
    : Exception("The update query failed.")
{
    internal UpdateQueryFailure Failure { get; } = failure;
    internal DateTimeOffset? RetryAt { get; } = retryAt;
}

internal interface IDownloadedUpdate : IDisposable
{
    string ArchivePath { get; }
}
