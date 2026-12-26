using StellaTide.Application.Updates;
using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac;

internal enum UpdateStage
{
    Idle, Checking, VerifyingToken, RemovingToken, Current, Available, Downloading, Downloaded,
    NetworkError, RateLimited, Denied, InvalidRelease, VerificationFailed, SaveFailed,
    Installing, Installed, VerifyingPackage, ManualInstall, RecoveryRequired
}

internal enum InstallIssue
{
    None, Location, Translocated, Preparation, Launch, LaunchTimeout, Connection, Identity, Rollback
}
internal sealed record InstallResult(UpdateStage Stage, string? RecoveryFolder = null, InstallIssue Issue = InstallIssue.None);
internal sealed record UpdateState(UpdateStage Stage = UpdateStage.Idle, UpdateRelease? Release = null, int? Percent = null,
    InstallIssue Issue = InstallIssue.None, bool Reconnecting = false)
{
    internal UpdateAccess Access { get; init; } = new(false, UpdateChannel.GitHubAnonymous);
    internal UpdateQuota? Quota { get; init; }
    internal UpdateProblem? ChannelProblem { get; init; }
    internal DateTimeOffset? RetryAt { get; init; }
    internal bool HandingOff => Stage is UpdateStage.Installing or UpdateStage.Installed;
    internal bool CanChangeChannel => !HandingOff && Stage is not (UpdateStage.Checking or
        UpdateStage.VerifyingToken or UpdateStage.RemovingToken or UpdateStage.Downloading or
        UpdateStage.Downloaded or UpdateStage.VerifyingPackage or UpdateStage.ManualInstall or UpdateStage.RecoveryRequired);
}

// Check, download and restart are separate actions. A download can never start
// an installation, and there is no persisted path to trust on the next launch.
internal sealed class MacUpdater(MacGitHubUpdates source, Func<string> downloadsFolder,
    Func<UpdateRelease, string, CancellationToken, Task<InstallResult>>? install = null,
    MacUpdatePreferences? preferences = null,
    Func<InstallIssue>? checkLocation = null,
    Func<UpdateRelease, string, InstallIssue, CancellationToken, InstallResult>? prepareForFinder = null) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private volatile UpdateState _state = preferences is null ? new() : new() { Access = preferences.InitialAccess };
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

    internal Task CheckAsync(bool atLaunch = false) => Start(UpdateStage.Checking, atLaunch);
    internal Task VerifyAndSaveAsync(string candidate) => Start(UpdateStage.VerifyingToken, candidate: candidate);
    internal Task RemoveTokenAsync() => Start(UpdateStage.RemovingToken);
    internal Task DownloadAsync() => Start(UpdateStage.Downloading);
    internal Task RestartAsync() => Start(UpdateStage.Installing);
    internal Task PrepareForFinderAsync() => Start(UpdateStage.VerifyingPackage);

    internal void SelectChannel(UpdateChannel channel)
    {
        lock (_gate)
        {
            if (_stopping || _active != null || preferences == null || !_state.CanChangeChannel ||
                !_state.Access.HasToken || _state.Access.Preferred == channel ||
                channel is not (UpdateChannel.GitHubAnonymous or UpdateChannel.GitHubPersonal)) return;
            preferences.Select(channel);
            // Do not present an offer or quota from the previous channel.
            _state = new() { Access = new(true, channel) };
            Changed?.Invoke();
        }
    }

    private Task Start(UpdateStage operation, bool atLaunch = false, string? candidate = null)
    {
        lock (_gate)
        {
            if (_stopping || _active != null || _state.Stage is UpdateStage.Installed or UpdateStage.RecoveryRequired)
                return _worker;
            var previous = _state;
            var editing = operation is UpdateStage.VerifyingToken or UpdateStage.RemovingToken;
            if (editing && (preferences == null || !previous.CanChangeChannel ||
                operation == UpdateStage.RemovingToken && !previous.Access.HasToken)) return Task.CompletedTask;
            var release = operation == UpdateStage.Checking ? null : previous.Release;
            if (operation == UpdateStage.Downloading && (release is null ||
                _state.Stage is UpdateStage.Downloaded or UpdateStage.ManualInstall))
                return Task.CompletedTask;
            if (operation == UpdateStage.Installing && (install == null || previous.Stage != UpdateStage.Downloaded ||
                previous.Issue != InstallIssue.None || release is null || _download is null)) return Task.CompletedTask;
            if (operation == UpdateStage.VerifyingPackage && (release is null ||
                !(previous.Stage == UpdateStage.ManualInstall && _finderPath != null ||
                  previous.Stage == UpdateStage.Downloaded && _download != null &&
                      previous.Issue is InstallIssue.Translocated or InstallIssue.Location))) return Task.CompletedTask;

            _active = new();
            var token = _active.Token;
            var package = operation is UpdateStage.Installing or UpdateStage.VerifyingPackage
                ? _download ?? _finderPath : null;
            _finderPath = null;
            _download = null;
            _state = new(operation, release)
            {
                Access = operation == UpdateStage.Checking
                    ? previous.Access with { Verified = false, Fallback = null } : previous.Access,
                Quota = operation == UpdateStage.Checking ? null : previous.Quota
            };
            _worker = Task.Run(() => RunAsync(operation, previous, package, atLaunch, candidate, token));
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

    private InstallIssue Location()
    {
        // Location errors cannot invalidate an otherwise verified download.
        try { return checkLocation?.Invoke() ?? InstallIssue.None; }
        catch (Exception) { return InstallIssue.Location; }
    }

    private static UpdateState Checked(MacUpdateQuery query, UpdateAccess access)
    {
        var offer = query.Release?.Version > Program.VersionNumber ? query.Release : null;
        return new(offer == null ? UpdateStage.Current : UpdateStage.Available, offer)
        {
            Access = access,
            Quota = access.Verified ? query.Quota : null
        };
    }

    private async Task<UpdateState> CheckSourceAsync(UpdateAccess access, bool atLaunch, CancellationToken token)
    {
        try
        {
            if (access.Preferred == UpdateChannel.GitHubPersonal)
            {
                var saved = preferences!.ReadToken(allowInteraction: !atLaunch);
                if (saved is null) access = access with { Fallback = UpdateQueryFailure.Unreadable };
                else
                {
                    try
                    {
                        var result = await source.QueryAsync(saved, token).ConfigureAwait(false);
                        return Checked(result, access with { Verified = true });
                    }
                    catch (UpdateQueryException ex) when (ex.Failure is
                        UpdateQueryFailure.InvalidToken or UpdateQueryFailure.Unverified)
                    {
                        access = access with { Fallback = ex.Failure };
                    }
                }
            }

            // Discard a partially authenticated scan. A denied, rate-limited or
            // failed connection never gets a second attempt under another identity.
            token.ThrowIfCancellationRequested();
            return Checked(await source.QueryAsync(null, token).ConfigureAwait(false), access);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            var failure = error as UpdateQueryException;
            var stage = failure?.Failure switch
            {
                UpdateQueryFailure.RateLimited => UpdateStage.RateLimited,
                UpdateQueryFailure.Denied => UpdateStage.Denied,
                _ when error is HttpRequestException or TimeoutException or OperationCanceledException =>
                    UpdateStage.NetworkError,
                _ => UpdateStage.InvalidRelease
            };
            return new(stage) { Access = access, RetryAt = failure?.RetryAt };
        }
    }

    private async Task<UpdateState> EditTokenAsync(UpdateState previous, bool remove, string? candidate,
        CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (remove)
            {
                if (preferences!.TryRemove()) return new();
            }
            else
            {
                // A candidate must succeed on every page on its own. Reuse the
                // result as the check, and never overwrite the old item on failure.
                if (string.IsNullOrEmpty(candidate)) throw new UpdateQueryException(UpdateQueryFailure.InvalidToken);
                var result = await source.QueryAsync(candidate, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (preferences!.TrySave(candidate))
                    return Checked(result, new(true, UpdateChannel.GitHubPersonal, Verified: true));
            }
            return previous with { ChannelProblem = new(UpdateQueryFailure.SaveFailed) };
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            var problem = error is UpdateQueryException e ? new UpdateProblem(e.Failure, e.RetryAt)
                : new UpdateProblem(UpdateQueryFailure.Unavailable);
            return previous with { ChannelProblem = problem };
        }
    }

    private async Task RunAsync(UpdateStage operation, UpdateState previous, string? package,
        bool atLaunch, string? candidate, CancellationToken token)
    {
        var release = _state.Release;
        string? verified = null;
        string? finderPath = null;
        UpdateState next;
        try
        {
            if (operation is UpdateStage.VerifyingToken or UpdateStage.RemovingToken)
            {
                next = await EditTokenAsync(previous, operation == UpdateStage.RemovingToken, candidate, token)
                    .ConfigureAwait(false);
            }
            else if (release is null)
            {
                token.ThrowIfCancellationRequested();
                next = await CheckSourceAsync(_state.Access, atLaunch, token).ConfigureAwait(false);
            }
            else if (package != null)
            {
                token.ThrowIfCancellationRequested();
                if (operation == UpdateStage.VerifyingPackage)
                {
                    // The ZIP may have changed while waiting for a click, even after a rollback.
                    var result = (prepareForFinder ?? MacUpdateInstaller.PrepareForFinder)(
                        release, package, previous.Issue, token);
                    next = new(result.Stage, release, Issue: result.Issue);
                    if (result.Stage == UpdateStage.ManualInstall) finderPath = package;
                }
                else if (Location() is not InstallIssue.None and var issue)
                {
                    // The app can move between download and restart. Leave its workers running.
                    verified = package;
                    next = new(UpdateStage.Downloaded, release, Issue: issue);
                }
                else
                {
                    var result = await install!(release, package, token).ConfigureAwait(false);
                    next = new(result.Stage, release, Issue: result.Issue);
                    finderPath = result.Stage switch
                    {
                        UpdateStage.ManualInstall => package,
                        UpdateStage.RecoveryRequired => result.RecoveryFolder,
                        _ => null
                    };
                }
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
                next = new(UpdateStage.Downloaded, release, Issue: Location());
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
            _state = operation is UpdateStage.Downloading or UpdateStage.Installing or UpdateStage.VerifyingPackage
                ? next with { Access = previous.Access, Quota = previous.Quota } : next;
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
