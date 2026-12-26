using StellaTide.Application.Updates;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Infrastructure;

internal interface IBundleSwap : IDisposable
{
    string StagedApp { get; }
    bool RecoveryRequired { get; }
    void Swap();
    void Rollback();
    void Complete();
}

internal static class MacUpdateInstaller
{
    internal static InstallIssue CheckLocation()
    {
        try
        {
            BundleSwap.CheckLocation(MacBundleVerifier.CurrentApp());
            return InstallIssue.None;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return LocationIssue();
        }
    }

    private static InstallIssue LocationIssue() =>
        MacBundleVerifier.CheckLocation(Environment.ProcessPath) == InstallIssue.Translocated
            ? InstallIssue.Translocated : InstallIssue.Location;

    private static void ValidateUpgrade(UpdateRelease release, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MacGitHubUpdates.ValidateSource(release);
        if (release.Version <= Program.VersionNumber) throw new InvalidDataException("Expected an upgrade.");
    }

    // Finder can be requested long after the original download or rollback.
    // Never use a prior check or a remembered failure reason as proof of safety.
    internal static InstallResult PrepareForFinder(UpdateRelease release, string zipPath, InstallIssue issue,
        CancellationToken cancellationToken)
    {
        ValidateUpgrade(release, cancellationToken);
        VerifyForFinder(zipPath, release, cancellationToken);
        return new(UpdateStage.ManualInstall, Issue: issue);
    }

    internal static async Task<InstallResult> InstallAsync(UpdateRelease release, string zipPath,
        CancellationToken cancellationToken, Func<bool>? transfer = null)
    {
        ValidateUpgrade(release, cancellationToken);

        string installed;
        BundleSwap exchange;
        try
        {
            installed = MacBundleVerifier.CurrentApp();
            exchange = new BundleSwap(installed);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return PrepareForFinder(release, zipPath, LocationIssue(), cancellationToken);
        }

        using (exchange)
        {
            // Capture the original inodes first. The swap checks them again after verification.
            try { MacBundleVerifier.Verify(installed, Program.VersionNumber, cancellationToken); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                return PrepareForFinder(release, zipPath, InstallIssue.Location, cancellationToken);
            }
            bool VerifyAndTransfer()
            {
                exchange.VerifyForHandoff();
                cancellationToken.ThrowIfCancellationRequested();
                return transfer?.Invoke() == true;
            }
            var result = await ApplyBundleAsync(exchange, installed, zipPath, release,
                (path, version, token) => MacRelaunch.OpenAsync(path, version, exchange.VerifyForHandoff, token, VerifyAndTransfer),
                cancellationToken).ConfigureAwait(false);
            if (result.Stage != UpdateStage.ManualInstall) return result;
            if (result.Issue == InstallIssue.Preparation)
                return PrepareForFinder(release, zipPath, result.Issue, cancellationToken);

            // A rolled-back launch already verified the extracted bundle. Check
            // that the original ZIP is still intact after any system prompts.
            MacUpdateArchive.VerifyDownload(zipPath, release, cancellationToken);
            DownloadDestination.RequireQuarantine(zipPath);
            return result;
        }
    }

    // A read-only installation can fail before we have ever seen the new
    // bundle. Check its identity and resource seal before offering Finder.
    internal static void VerifyForFinder(string zipPath, UpdateRelease release, CancellationToken cancellationToken)
    {
        var scratch = Directory.CreateTempSubdirectory("stellatide-verify-");
        try
        {
            var app = Path.Combine(scratch.FullName, "StellaTide.app");
            MacUpdateArchive.Extract(zipPath, release, app, cancellationToken);
            MacBundleVerifier.Verify(app, release.Version, cancellationToken);
            DownloadDestination.RequireQuarantine(zipPath);
        }
        finally
        {
            try { scratch.Delete(recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine("StellaTide · MAC_VERIFICATION_COPY_RETAINED");
            }
        }
    }

    internal static Task<InstallResult> ApplyBundleAsync(BundleSwap exchange, string installed, string zipPath,
        UpdateRelease release, Func<string, Version, CancellationToken, Task> open, CancellationToken cancellationToken)
    {
        void Prepare()
        {
            MacUpdateArchive.Extract(zipPath, release, exchange.StagedApp, cancellationToken);
            MacBundleVerifier.Verify(exchange.StagedApp, release.Version, cancellationToken);
            MacBundleVerifier.Quarantine(exchange.StagedApp);
        }

        Task Launch()
        {
            try
            {
                MacBundleVerifier.Verify(installed, release.Version, cancellationToken);
                MacBundleVerifier.RequireQuarantine(installed);
            }
            catch (IOException)
            {
                // Failure to verify the exchanged bundle precedes any launch request.
                throw new MacRelaunchException(InstallIssue.Identity);
            }
            return open(installed, release.Version, cancellationToken);
        }

        return ApplyAsync(exchange, Prepare, Launch, cancellationToken);
    }

    internal static async Task<InstallResult> ApplyAsync(IBundleSwap exchange, Action prepare,
        Func<Task> launch, CancellationToken cancellationToken)
    {
        bool swapped = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            prepare();
            cancellationToken.ThrowIfCancellationRequested();
            exchange.Swap();
            swapped = true;
            cancellationToken.ThrowIfCancellationRequested();
            await launch().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (swapped)
            {
                try { exchange.Rollback(); }
                catch (Exception) { return Recovery(exchange); }
            }
            if (exchange.RecoveryRequired) return Recovery(exchange);
            cancellationToken.ThrowIfCancellationRequested();
            if (error is InvalidDataException) return new(UpdateStage.VerificationFailed);
            var issue = !swapped ? InstallIssue.Preparation :
                error is MacRelaunchException relaunch ? relaunch.Issue : InstallIssue.Launch;
            return new(UpdateStage.ManualInstall, Issue: issue);
        }

        // An acknowledged app now owns the installation. Cleanup failure must
        // never swap it back underneath the new process. The backup stays put.
        try { exchange.Complete(); }
        catch (Exception) { Console.Error.WriteLine("StellaTide · MAC_BACKUP_RETAINED"); }
        return new(UpdateStage.Installed);
    }

    private static InstallResult Recovery(IBundleSwap exchange) =>
        new(UpdateStage.RecoveryRequired, Path.GetDirectoryName(exchange.StagedApp), InstallIssue.Rollback);
}
