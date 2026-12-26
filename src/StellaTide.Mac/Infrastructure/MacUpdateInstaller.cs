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
    internal static async Task<InstallResult> InstallAsync(UpdateRelease release, string zipPath,
        CancellationToken cancellationToken, Action? beforeHandoff = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MacGitHubUpdates.ValidateSource(release);
        if (release.Version <= Program.VersionNumber) throw new InvalidDataException("Expected an upgrade.");

        string installed;
        BundleSwap exchange;
        try
        {
            installed = MacBundleVerifier.CurrentApp();
            exchange = new BundleSwap(installed);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return Manual(InstallIssue.Location);
        }

        InstallResult Manual(InstallIssue issue)
        {
            // The original download may have changed while macOS asked for confirmation.
            if (issue == InstallIssue.Launch) MacUpdateArchive.VerifyDownload(zipPath, release, cancellationToken);
            else VerifyForFinder(zipPath, release, cancellationToken);
            DownloadDestination.RequireQuarantine(zipPath);
            return new(UpdateStage.ManualInstall, Issue: issue);
        }

        using (exchange)
        {
            // Capture the original inodes first. The swap checks them again after verification.
            try { MacBundleVerifier.Verify(installed, Program.VersionNumber, cancellationToken); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                return Manual(InstallIssue.Location);
            }
            void VerifyAndTransfer()
            {
                exchange.VerifyForHandoff();
                cancellationToken.ThrowIfCancellationRequested();
                beforeHandoff?.Invoke();
            }
            var result = await ApplyBundleAsync(exchange, installed, zipPath, release,
                (path, version, token) => MacRelaunch.OpenAsync(path, version, VerifyAndTransfer, token),
                cancellationToken).ConfigureAwait(false);
            return result.Stage == UpdateStage.ManualInstall ? Manual(result.Issue) : result;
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
            MacBundleVerifier.Verify(installed, release.Version, cancellationToken);
            MacBundleVerifier.RequireQuarantine(installed);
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
            return new(UpdateStage.ManualInstall, Issue: swapped ? InstallIssue.Launch : InstallIssue.Preparation);
        }

        // An acknowledged app now owns the installation. Cleanup failure must
        // never swap it back underneath the new process. The backup stays put.
        try { exchange.Complete(); }
        catch (Exception) { Console.Error.WriteLine("StellaTide · MAC_BACKUP_RETAINED"); }
        return new(UpdateStage.Installed);
    }

    private static InstallResult Recovery(IBundleSwap exchange) =>
        new(UpdateStage.RecoveryRequired, Path.GetDirectoryName(exchange.StagedApp), InstallIssue.Launch);
}
