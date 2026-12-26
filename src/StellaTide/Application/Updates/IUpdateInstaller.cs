namespace StellaTide.Application.Updates;

internal enum UpdateBlocker { Diagnostics, FileInUse }

// No installation has started. The same verified download can be retried.
internal sealed class UpdateBlockedException(UpdateBlocker reason) : System.IO.IOException
{
    internal UpdateBlocker Reason { get; } = reason;
}

internal interface IUpdateInstaller
{
    bool IsSupported { get; }

    // Successful handoff allows the caller to remove the download and exit normally.
    Task StartAsync(string archivePath, UpdateRelease release, CancellationToken cancellationToken);
}
