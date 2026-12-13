namespace StellaTide.Application.Updates;

internal interface IUpdateInstaller
{
    bool IsSupported { get; }

    // Successful handoff allows the caller to remove the download and exit normally.
    Task StartAsync(string archivePath, UpdateRelease release, CancellationToken cancellationToken);
}
