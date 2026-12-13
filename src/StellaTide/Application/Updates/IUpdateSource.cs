namespace StellaTide.Application.Updates;

internal interface IUpdateSource
{
    string Name { get; }

    Task<UpdateRelease> GetLatestAsync(CancellationToken cancellationToken);

    // The caller owns the verified package until handoff or shutdown.
    Task<IDownloadedUpdate> DownloadAsync(
        UpdateRelease release, IProgress<long> bytesReceived, CancellationToken cancellationToken);
}

internal interface IDownloadedUpdate : IDisposable
{
    string ArchivePath { get; }
}
