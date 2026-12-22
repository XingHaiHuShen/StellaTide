namespace StellaTide.Application.Updates;

// No installation has started. The same verified download can be retried.
internal sealed class DiagnosticInProgressException : System.IO.IOException;

internal interface IUpdateInstaller
{
    bool IsSupported { get; }

    // Successful handoff allows the caller to remove the download and exit normally.
    Task StartAsync(string archivePath, UpdateRelease release, CancellationToken cancellationToken);
}
