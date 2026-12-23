using System.Net;
using StellaTide.Application.Updates;
using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac;

internal enum UpdateStage
{
    Idle, Checking, Current, Available, Downloading, Downloaded,
    NetworkError, RateLimited, InvalidRelease, VerificationFailed, SaveFailed,
    Installing, Installed, ManualInstall, RecoveryRequired
}

internal enum InstallIssue { None, Location, Preparation, Launch }
internal sealed record InstallResult(UpdateStage Stage, string? RecoveryFolder = null, InstallIssue Issue = InstallIssue.None);
internal sealed record UpdateState(UpdateStage Stage = UpdateStage.Idle, UpdateRelease? Release = null, int? Percent = null,
    InstallIssue Issue = InstallIssue.None, bool Reconnecting = false)
{
    internal bool HandingOff => Stage is UpdateStage.Installing or UpdateStage.Installed;
}

// Check, download and restart are separate actions. A download can never start
// an installation, and there is no persisted path to trust on the next launch.
internal sealed class MacUpdater(MacGitHubUpdates source, Func<string> downloadsFolder,
    Func<UpdateRelease, string, CancellationToken, Task<InstallResult>>? install = null) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private volatile UpdateState _state = new();
    private Task _worker = Task.CompletedTask;
    private CancellationTokenSource? _active;
    private bool _stopping;
    private string? _download;
    private string? _finderPath;

    internal UpdateState State => _state;
    // CheckAsync creates this URI from the validated version. Never pass a signed redirect to the browser.
    internal Uri? BrowserDownload => _state is { Stage: UpdateStage.NetworkError, Release: { } release }
        ? release.DownloadUri : null;
    internal string? FinderPath { get { lock (_gate) return _finderPath; } }
    internal event Action? Changed;

    internal Task CheckAsync() => Start(UpdateStage.Checking);
    internal Task DownloadAsync() => Start(UpdateStage.Downloading);
    internal Task RestartAsync() => Start(UpdateStage.Installing);

    private Task Start(UpdateStage operation)
    {
        lock (_gate)
        {
            if (_stopping || _active != null || _state.Stage is UpdateStage.Installed or UpdateStage.RecoveryRequired)
                return _worker;
            var release = operation == UpdateStage.Checking ? null : _state.Release;
            if (operation == UpdateStage.Downloading && (release is null ||
                _state.Stage is UpdateStage.Downloaded or UpdateStage.ManualInstall))
                return Task.CompletedTask;
            if (operation == UpdateStage.Installing && (install == null || _state.Stage != UpdateStage.Downloaded ||
                release is null || _download is null)) return Task.CompletedTask;

            _active = new();
            var token = _active.Token;
            _finderPath = null;
            var package = operation == UpdateStage.Installing ? _download : null;
            _download = null;
            _state = new(operation, release);
            _worker = Task.Run(() => RunAsync(release, package, token));
            Changed?.Invoke();
            return _worker;
        }
    }

    internal void CancelDownload()
    {
        lock (_gate)
        {
            if (_state.Stage == UpdateStage.Downloading) _active?.Cancel();
        }
    }

    private async Task RunAsync(UpdateRelease? release, string? package, CancellationToken token)
    {
        string? verified = null;
        string? finderPath = null;
        UpdateState next;
        try
        {
            if (release is null)
            {
                var latest = await source.CheckAsync(token).ConfigureAwait(false);
                next = latest != null && latest.Version > Program.VersionNumber
                    ? new(UpdateStage.Available, latest) : new(UpdateStage.Current);
            }
            else if (package != null)
            {
                token.ThrowIfCancellationRequested();
                var result = await install!(release, package, token).ConfigureAwait(false);
                next = new(result.Stage, release, Issue: result.Issue);
                finderPath = result.Stage switch
                {
                    UpdateStage.ManualInstall => package,
                    UpdateStage.RecoveryRequired => result.RecoveryFolder,
                    _ => null
                };
            }
            else
            {
                token.ThrowIfCancellationRequested();
                var name = MacGitHubUpdates.Package(release.Version);
                var folder = downloadsFolder();
                var path = Path.Combine(folder, name);
                // Never trust or overwrite an earlier download, including a broken symlink.
                if (Path.Exists(path))
                    path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)}-{Path.GetRandomFileName()[..8]}.zip");
                var progress = new TransferProgress(this, release.Size);
                await source.DownloadAsync(release, path, progress, token, progress.Reconnect)
                    .ConfigureAwait(false);
                verified = path;
                next = new(UpdateStage.Downloaded, release);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            next = release is null ? new() : new(UpdateStage.Available, release);
        }
        catch (Exception error)
        {
            // A transport error can contain a signed CDN URL. Keep only an actionable category.
            next = new(error switch
            {
                _ when package != null => UpdateStage.VerificationFailed,
                HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden }
                    when release is null => UpdateStage.RateLimited,
                InvalidDataException => release is null ? UpdateStage.InvalidRelease : UpdateStage.VerificationFailed,
                HttpRequestException or TimeoutException or OperationCanceledException => UpdateStage.NetworkError,
                _ => release is null ? UpdateStage.InvalidRelease : UpdateStage.SaveFailed
            }, release);
        }

        lock (_gate)
        {
            _active!.Dispose();
            _active = null;
            if (_stopping) return;
            _download = verified;
            _finderPath = finderPath;
            _state = next;
            Changed?.Invoke();
        }
    }

    // Process progress synchronously, so a late callback cannot replace a final result.
    private sealed class TransferProgress(MacUpdater owner, long size) : IProgress<long>
    {
        public void Report(long value) => Update(value, reconnecting: false);
        internal void Reconnect(long offset) => Update(offset, reconnecting: true);

        private void Update(long value, bool reconnecting)
        {
            lock (owner._gate)
            {
                int? percent = value > 0 ? (int)(100 * value / size) : null;
                if (owner._stopping || (percent == owner._state.Percent && reconnecting == owner._state.Reconnecting)) return;
                owner._state = owner._state with { Percent = percent, Reconnecting = reconnecting };
                owner.Changed?.Invoke();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task pending;
        lock (_gate)
        {
            _stopping = true;
            _download = _finderPath = null;
            pending = _worker;
            _active?.Cancel();
        }
        await pending.ConfigureAwait(false);
        source.Dispose();
    }
}
