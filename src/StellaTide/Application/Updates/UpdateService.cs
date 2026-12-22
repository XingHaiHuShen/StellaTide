using System.IO;

namespace StellaTide.Application.Updates;

internal enum UpdatePhase
{
    Idle,
    Checking,
    VerifyingToken,
    Current,
    Ahead,
    Available,
    Downloading,
    Ready,
    Installing,
    Restarting,
    CheckFailed,
    DownloadFailed,
    VerificationFailed,
    InstallFailed
}

internal sealed record UpdateState(UpdatePhase Phase, UpdateRelease? Release = null, long Received = 0)
{
    internal UpdateAccess? Access { get; init; }
    internal UpdateProblem? Problem { get; init; }
    internal bool DiagnosticsOpen { get; init; }
}

// One operation per app instance. Hiding the settings view does not cancel an
// explicitly requested download, and a background check cannot start an install.
internal sealed class UpdateService(
    IUpdateSource source, IUpdateInstaller installer, Version version,
    PersonalUpdateChannel? personalChannel = null) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private UpdateState _state = new(UpdatePhase.Idle)
    {
        Access = personalChannel is null ? null : new UpdateAccess(personalChannel.Store.HasToken,
            personalChannel.Store.UsePersonal ? UpdateChannel.GitHubPersonal : UpdateChannel.GitHubAnonymous)
    };
    private CancellationTokenSource? _active;
    private Task<UpdateProblem?> _worker = Task.FromResult<UpdateProblem?>(null);
    private Task? _shutdown;
    private IDownloadedUpdate? _package;

    private IUpdateSource SourceFor(UpdateState state) => state.Access?.Effective switch
    {
        UpdateChannel.GitHubPersonal => personalChannel!.Source,
        _ => source
    };

    internal string SourceName => SourceFor(Current).Name;
    internal Version InstalledVersion { get; } = new(version.Major, version.Minor, version.Build);
    internal bool CanInstall => installer.IsSupported;
    internal event Action? Changed;

    internal UpdateState Current
    {
        get { lock (_gate) { return _state; } }
    }

    internal Task CheckAsync() => StartAsync(UpdatePhase.Checking);
    internal Task DownloadAsync() => StartAsync(UpdatePhase.Downloading);
    internal Task InstallAsync() => StartAsync(UpdatePhase.Installing);
    internal Task<UpdateProblem?> VerifyAndSaveAsync(string candidate) =>
        StartAsync(UpdatePhase.VerifyingToken, candidate);

    internal bool TrySelectChannel(UpdateChannel channel) => ChangeChannel(channel, remove: false);
    internal bool TryRemoveToken() => ChangeChannel(UpdateChannel.GitHubAnonymous, remove: true);

    private bool ChangeChannel(UpdateChannel channel, bool remove)
    {
        lock (_gate)
        {
            var personal = channel == UpdateChannel.GitHubPersonal;
            if (personalChannel is null || _state.Access is not { } access ||
                _shutdown is not null || _active is not null || _state.Phase == UpdatePhase.Restarting ||
                (!remove && _package is not null) || (personal && !access.HasToken) ||
                channel is not (UpdateChannel.GitHubAnonymous or UpdateChannel.GitHubPersonal))
            {
                return false;
            }
            if (!remove && access.Preferred == channel) return true;

            var store = personalChannel.Store;
            if (!(remove ? store.TryRemove() : store.TrySelect(personal))) return false;
            var changed = new UpdateAccess(!remove && access.HasToken, channel);
            // A result from another channel must never start a download. A verified ZIP
            // already waiting for restart no longer needs the source or its credential.
            _state = (_package is null ? new UpdateState(UpdatePhase.Idle) : _state) with { Access = changed };
            Changed?.Invoke();
            return true;
        }
    }

    private Task<UpdateProblem?> StartAsync(UpdatePhase operation, string? candidate = null)
    {
        lock (_gate)
        {
            var validating = operation == UpdatePhase.VerifyingToken;
            if (_shutdown is not null || _active is not null || _state.Phase == UpdatePhase.Restarting)
            {
                return validating ? Task.FromResult<UpdateProblem?>(new(UpdateQueryFailure.Busy)) : _worker;
            }

            var previous = _state;
            var allowed = operation switch
            {
                UpdatePhase.Checking => _package is null,
                UpdatePhase.VerifyingToken => personalChannel is not null && _package is null,
                UpdatePhase.Downloading => CanInstall && previous.Phase is UpdatePhase.Available or UpdatePhase.DownloadFailed,
                UpdatePhase.Installing => CanInstall && previous.Phase == UpdatePhase.Ready && _package is not null,
                _ => false
            };
            if (!allowed)
            {
                return Task.FromResult<UpdateProblem?>(new(UpdateQueryFailure.Busy));
            }

            var active = new CancellationTokenSource();
            _active = active;
            _state = operation == UpdatePhase.Checking
                ? new UpdateState(operation) { Access = previous.Access is { } a ? a with { Fallback = null } : null }
                : previous with { Phase = operation, Received = 0, DiagnosticsOpen = false };
            _worker = Task.Run(() => RunAsync(operation, previous, active, candidate));
            Changed?.Invoke();
            return _worker;
        }
    }

    internal void Cancel()
    {
        lock (_gate)
        {
            if (_state.Phase is UpdatePhase.Checking or UpdatePhase.Downloading or UpdatePhase.VerifyingToken)
            {
                _ = _active?.CancelAsync();
            }
        }
    }

    // A validation result belongs to its editor. Closing it must not affect a
    // startup check, an explicit download or an installer handoff.
    internal void CancelVerification()
    {
        lock (_gate)
        {
            if (_state.Phase == UpdatePhase.VerifyingToken) _ = _active?.CancelAsync();
        }
    }

    private UpdateState Checked(UpdateRelease release, UpdateAccess? access)
    {
        var phase = release.Version.CompareTo(InstalledVersion) switch
        {
            > 0 => UpdatePhase.Available,
            < 0 => UpdatePhase.Ahead,
            _ => UpdatePhase.Current
        };
        return new UpdateState(phase, release) { Access = access };
    }

    private async Task<UpdateState> CheckSourceAsync(UpdateAccess? access, CancellationToken token)
    {
        try
        {
            if (access is { Preferred: UpdateChannel.GitHubPersonal } && personalChannel is not null)
            {
                access = access with { Fallback = null };
                var saved = personalChannel.Store.ReadToken();
                if (saved is null)
                {
                    access = access with { Fallback = UpdateQueryFailure.Unreadable, Verified = false };
                }
                else
                {
                    try
                    {
                        var release = await personalChannel.Source.GetPersonalLatestAsync(saved, token).ConfigureAwait(false);
                        return Checked(release, access with { Verified = true });
                    }
                    catch (UpdateQueryException ex) when (
                        ex.Failure is UpdateQueryFailure.InvalidToken or UpdateQueryFailure.Unverified)
                    {
                        access = access with { Fallback = ex.Failure, Verified = false };
                    }
                }
            }

            // Only missing/unusable saved credentials reach this path from the personal channel.
            // A denied or rate-limited request, network failure or cancelled check never retries.
            token.ThrowIfCancellationRequested();
            return Checked(await source.GetLatestAsync(token).ConfigureAwait(false), access);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            return new UpdateState(UpdatePhase.CheckFailed)
            {
                Access = access,
                Problem = ex is UpdateQueryException e ? new(e.Failure, e.RetryAt) : null
            };
        }
    }

    private async Task<UpdateProblem?> RunAsync(
        UpdatePhase operation, UpdateState previous, CancellationTokenSource active, string? candidate)
    {
        var next = previous;
        UpdateProblem? problem = null;
        IDownloadedUpdate? downloaded = null;
        try
        {
            var token = active.Token;
            token.ThrowIfCancellationRequested();
            switch (operation)
            {
                case UpdatePhase.Checking:
                    next = await CheckSourceAsync(previous.Access, token).ConfigureAwait(false);
                    break;
                case UpdatePhase.VerifyingToken:
                    if (candidate is not { Length: > 0 and <= 4096 })
                    {
                        problem = new(UpdateQueryFailure.InvalidToken);
                        break;
                    }
                    var latest = await personalChannel!.Source.GetPersonalLatestAsync(candidate, token).ConfigureAwait(false);
                    next = Checked(latest, new UpdateAccess(true, UpdateChannel.GitHubPersonal, Verified: true));
                    break;
                case UpdatePhase.Downloading:
                    var progress = new DownloadProgress(this, active);
                    var origin = SourceFor(previous);
                    downloaded = await origin.DownloadAsync(previous.Release!, progress, token).ConfigureAwait(false);
                    next = previous with { Phase = UpdatePhase.Ready };
                    break;
                case UpdatePhase.Installing:
                    await installer.StartAsync(_package!.ArchivePath, previous.Release!, token).ConfigureAwait(false);
                    next = previous with { Phase = UpdatePhase.Restarting, DiagnosticsOpen = false };
                    break;
            }
        }
        catch (Exception) when (active.IsCancellationRequested)
        {
            // Cancel restores the last stable state, including a previous check result.
        }
        catch (Exception ex) when (operation == UpdatePhase.VerifyingToken)
        {
            problem = ex is UpdateQueryException e
                ? new(e.Failure, e.RetryAt) : new(UpdateQueryFailure.Unavailable);
        }
        catch (DiagnosticInProgressException) when (operation == UpdatePhase.Installing)
        {
            next = previous with { DiagnosticsOpen = true };
        }
        catch (Exception ex)
        {
            // Never surface transport exceptions (which can include signed URLs).
            next = new UpdateState(operation switch
            {
                UpdatePhase.Checking => UpdatePhase.CheckFailed,
                _ when ex is InvalidDataException => UpdatePhase.VerificationFailed,
                UpdatePhase.Downloading => UpdatePhase.DownloadFailed,
                _ => UpdatePhase.InstallFailed
            }, operation == UpdatePhase.Checking ? null : previous.Release) { Access = previous.Access };
        }

        lock (_gate)
        {
            if (active.IsCancellationRequested && next.Phase != UpdatePhase.Restarting)
            {
                next = previous;
                problem = new(UpdateQueryFailure.Cancelled);
                downloaded?.Dispose();
            }
            else if (operation == UpdatePhase.VerifyingToken && problem is null &&
                !personalChannel!.Store.TrySave(candidate!))
            {
                // Save only after validation and after checking cancellation under the same lock.
                next = previous;
                problem = new(UpdateQueryFailure.SaveFailed);
            }
            else if (operation == UpdatePhase.Installing && next.Phase != UpdatePhase.Ready)
            {
                _package?.Dispose();
                _package = null;
            }
            else if (downloaded is not null)
            {
                _package = downloaded;
            }
            _active = null;
            active.Dispose();
            _state = next;
            if (_shutdown is null)
            {
                Changed?.Invoke();
            }
        }
        return problem;
    }

    private sealed class DownloadProgress(UpdateService owner, CancellationTokenSource operation) : IProgress<long>
    {
        public void Report(long value)
        {
            lock (owner._gate)
            {
                var state = owner._state;
                if (operation != owner._active || operation.IsCancellationRequested ||
                    value <= state.Received || value > state.Release!.Size)
                {
                    return;
                }
                owner._state = state with { Received = value };
                owner.Changed?.Invoke();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _shutdown ??= StopAsync(_active?.CancelAsync() ?? Task.CompletedTask, _worker);
            return new ValueTask(_shutdown);
        }
    }

    private async Task StopAsync(Task cancellation, Task worker)
    {
        await Task.WhenAll(cancellation, worker).ConfigureAwait(false);
        _package?.Dispose();
        _package = null;
    }
}
