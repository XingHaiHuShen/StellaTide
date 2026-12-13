using System.IO;

namespace StellaTide.Application.Updates;

internal enum UpdatePhase
{
    Idle,
    Checking,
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

internal sealed record UpdateState(UpdatePhase Phase, UpdateRelease? Release = null, long Received = 0);

// One operation per app instance. Hiding the settings view does not cancel an
// explicitly requested download, and a background check cannot start an install.
internal sealed class UpdateService(IUpdateSource source, IUpdateInstaller installer, Version version) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private UpdateState _state = new(UpdatePhase.Idle);
    private CancellationTokenSource? _active;
    private Task _worker = Task.CompletedTask;
    private Task? _shutdown;
    private IDownloadedUpdate? _package;

    internal string SourceName => source.Name;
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

    private Task StartAsync(UpdatePhase operation)
    {
        lock (_gate)
        {
            if (_shutdown is not null || _active is not null || _state.Phase == UpdatePhase.Restarting)
            {
                return _worker;
            }

            var previous = _state;
            var allowed = operation switch
            {
                UpdatePhase.Checking => _package is null,
                UpdatePhase.Downloading => CanInstall && previous.Phase is UpdatePhase.Available or UpdatePhase.DownloadFailed,
                UpdatePhase.Installing => CanInstall && previous.Phase == UpdatePhase.Ready && _package is not null,
                _ => false
            };
            if (!allowed)
            {
                return Task.CompletedTask;
            }

            var active = new CancellationTokenSource();
            _active = active;
            _state = new UpdateState(operation, operation == UpdatePhase.Checking ? null : previous.Release);
            _worker = Task.Run(() => RunAsync(operation, previous, active));
            Changed?.Invoke();
            return _worker;
        }
    }

    internal void Cancel()
    {
        lock (_gate)
        {
            if (_state.Phase is UpdatePhase.Checking or UpdatePhase.Downloading)
            {
                _ = _active?.CancelAsync();
            }
        }
    }

    private async Task RunAsync(UpdatePhase operation, UpdateState previous, CancellationTokenSource active)
    {
        var next = previous;
        IDownloadedUpdate? downloaded = null;
        try
        {
            var token = active.Token;
            token.ThrowIfCancellationRequested();
            switch (operation)
            {
                case UpdatePhase.Checking:
                    var latest = await source.GetLatestAsync(token).ConfigureAwait(false);
                    var phase = latest.Version.CompareTo(InstalledVersion) switch
                    {
                        > 0 => UpdatePhase.Available,
                        < 0 => UpdatePhase.Ahead,
                        _ => UpdatePhase.Current
                    };
                    next = new UpdateState(phase, latest);
                    break;
                case UpdatePhase.Downloading:
                    var progress = new DownloadProgress(this, active);
                    downloaded = await source.DownloadAsync(previous.Release!, progress, token).ConfigureAwait(false);
                    next = new UpdateState(UpdatePhase.Ready, previous.Release);
                    break;
                case UpdatePhase.Installing:
                    await installer.StartAsync(_package!.ArchivePath, previous.Release!, token).ConfigureAwait(false);
                    next = new UpdateState(UpdatePhase.Restarting, previous.Release);
                    break;
            }
        }
        catch (Exception) when (active.IsCancellationRequested)
        {
            // Cancel restores the last stable state, including a previous check result.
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
            }, operation == UpdatePhase.Checking ? null : previous.Release);
        }

        lock (_gate)
        {
            if (active.IsCancellationRequested && next.Phase != UpdatePhase.Restarting)
            {
                next = previous;
                downloaded?.Dispose();
            }
            else if (operation == UpdatePhase.Installing)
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
