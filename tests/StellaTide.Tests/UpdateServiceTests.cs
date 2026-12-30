using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Settings;
using StellaTide.Infrastructure.Updates;

namespace StellaTide.Tests;

public sealed class UpdateServiceTests : IAsyncLifetime, IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly Backend _backend = new();
    private readonly UpdateService _service;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "StellaTide.Tests", Guid.NewGuid().ToString("N"));

    public UpdateServiceTests() => _service = new UpdateService(_backend, _backend, new Version(1, 1, 0, 0));

    [Theory]
    [InlineData("1.0.9", nameof(UpdatePhase.Ahead))]
    [InlineData("1.1.0", nameof(UpdatePhase.Current))]
    [InlineData("1.1.1", nameof(UpdatePhase.Available))]
    [InlineData("1.10.0", nameof(UpdatePhase.Available))]
    public async Task CheckComparesThreePartVersionsWithoutDownloading(string version, string expected)
    {
        _backend.Release = _backend.Release with { Version = Version.Parse(version) };
        Assert.Equal(new Version(1, 1, 0), _service.InstalledVersion);
        Assert.Equal(_backend.Name, _service.SourceName);
        await _service.DownloadAsync();
        await _service.InstallAsync();
        Assert.Equal(UpdatePhase.Idle, _service.Current.Phase);

        await _service.CheckAsync();
        Assert.Equal(expected, _service.Current.Phase.ToString());
        Assert.Same(_backend.Release, _service.Current.Release);
        if (_service.Current.Phase != UpdatePhase.Available)
        {
            await _service.DownloadAsync();
        }
        await _service.InstallAsync();
        Assert.Empty(_backend.Downloads);
        Assert.Empty(_backend.Installs);
    }

    [Fact]
    public async Task UnsupportedBuildCanCheckButCannotDownloadOrInstall()
    {
        _backend.IsSupported = false;
        Assert.False(_service.CanInstall);
        await _service.CheckAsync();
        await _service.DownloadAsync();
        await _service.InstallAsync();
        Assert.Equal(UpdatePhase.Available, _service.Current.Phase);
        Assert.Empty(_backend.Downloads);

        _backend.IsSupported = true;
        await _service.DownloadAsync();
        _backend.IsSupported = false;
        await _service.InstallAsync();
        Assert.Equal(UpdatePhase.Ready, _service.Current.Phase);
        Assert.Empty(_backend.Installs);
    }

    [Fact]
    public async Task OverlappingActionsShareOneCheckAndCancellationRestoresPreviousResult()
    {
        await _service.CheckAsync();
        var previous = _service.Current;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _backend.Check = token =>
        {
            started.SetResult();
            return Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
        };
        var check = _service.CheckAsync();
        await started.Task.WaitAsync(Timeout);
        Assert.Equal(UpdatePhase.Checking, _service.Current.Phase);
        Assert.Same(check, _service.CheckAsync());
        Assert.Same(check, _service.DownloadAsync());
        Assert.Same(check, _service.InstallAsync());
        _service.Cancel();
        await check.WaitAsync(Timeout);
        Assert.Equal(previous, _service.Current);
        Assert.Equal(2, _backend.Checks);
    }

    [Fact]
    public async Task RecheckReplacesTheOfferedReleaseWithoutStartingADownload()
    {
        await _service.CheckAsync();
        _backend.Release = _backend.Release with { Version = new Version(1, 3, 0) };
        await _service.CheckAsync();
        Assert.Equal(new UpdateState(UpdatePhase.Available, _backend.Release), _service.Current);
        Assert.Empty(_backend.Downloads);

        _backend.Download = (_, _) => throw new TimeoutException();
        await _service.DownloadAsync();
        Assert.Same(_backend.Release, Assert.Single(_backend.Downloads));
        Assert.Equal(UpdatePhase.DownloadFailed, _service.Current.Phase);

        _backend.Check = _ => throw new TimeoutException();
        await _service.CheckAsync();
        Assert.Equal(new UpdateState(UpdatePhase.CheckFailed), _service.Current);
        await _service.DownloadAsync();
        Assert.Single(_backend.Downloads);
    }

    [Fact]
    public async Task DownloadContinuesWithoutViewAndOnlyReportsIncreasingInRangeProgress()
    {
        await _service.CheckAsync();
        var started = new TaskCompletionSource<IProgress<long>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _backend.Download = (progress, token) =>
        {
            started.SetResult(progress);
            return finish.Task.WaitAsync(token);
        };
        var observations = new List<UpdateState>();
        void Observe() => observations.Add(_service.Current);
        _service.Changed += Observe;
        var download = _service.DownloadAsync();
        var progress = await started.Task.WaitAsync(Timeout);
        Assert.Same(download, _service.DownloadAsync());
        Assert.Same(download, _service.CheckAsync());
        progress.Report(40);
        progress.Report(40);
        progress.Report(30);
        progress.Report(_backend.Release.Size + 1);
        _service.Changed -= Observe;
        progress.Report(_backend.Release.Size);
        Assert.Equal(_backend.Release.Size, _service.Current.Received);
        finish.SetResult();
        await download.WaitAsync(Timeout);

        _service.Changed += Observe;
        progress.Report(90);
        await _service.CheckAsync();
        await _service.DownloadAsync();
        Assert.Equal([0L, 40L], observations.Select(state => state.Received));
        Assert.All(observations, state => Assert.Equal(UpdatePhase.Downloading, state.Phase));
        Assert.Same(_backend.Release, Assert.Single(_backend.Downloads));
        Assert.Equal(new UpdateState(UpdatePhase.Ready, _backend.Release), _service.Current);
        Assert.Equal(1, _backend.Checks);
        Assert.Empty(_backend.Installs);
        Assert.Equal(0, _backend.Package.Disposals);
        await _service.DisposeAsync();
        await _service.DisposeAsync();
        Assert.Equal(1, _backend.Package.Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelOrShutdownDiscardsEvenALateSuccessfulDownload(bool shutdown)
    {
        await _service.CheckAsync();
        var previous = _service.Current;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _backend.Download = async (progress, token) =>
        {
            started.SetResult();
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            progress.Report(90);
        };
        var changes = new List<UpdatePhase>();
        _service.Changed += () => changes.Add(_service.Current.Phase);
        var download = _service.DownloadAsync();
        await started.Task.WaitAsync(Timeout);
        if (shutdown)
        {
            await _service.DisposeAsync().AsTask().WaitAsync(Timeout);
            await _service.CheckAsync();
            Assert.Equal(UpdatePhase.Downloading, Assert.Single(changes));
            Assert.Equal(1, _backend.Checks);
        }
        else
        {
            _service.Cancel();
            await download.WaitAsync(Timeout);
            Assert.Equal([UpdatePhase.Downloading, UpdatePhase.Available], changes);
        }
        Assert.True(download.IsCompletedSuccessfully);
        Assert.Equal(previous, _service.Current);
        Assert.Equal(1, _backend.Package.Disposals);
        Assert.Empty(_backend.Installs);
    }

    [Fact]
    public async Task TimeoutsAreFailuresAndDownloadCanBeRetriedWithoutAnotherCheck()
    {
        _backend.Check = _ => throw new TimeoutException();
        await _service.CheckAsync();
        Assert.Equal(new UpdateState(UpdatePhase.CheckFailed), _service.Current);
        _backend.Check = null;
        await _service.CheckAsync();
        _backend.Download = (_, _) => throw new TimeoutException();
        await _service.DownloadAsync();
        Assert.Equal(new UpdateState(UpdatePhase.DownloadFailed, _backend.Release), _service.Current);
        _backend.Download = null;
        await _service.DownloadAsync();
        Assert.Equal(UpdatePhase.Ready, _service.Current.Phase);
        Assert.Equal(2, _backend.Checks);
        Assert.Equal(2, _backend.Downloads.Count);
    }

    [Fact]
    public async Task InvalidDownloadRequiresFreshMetadataBeforeRetry()
    {
        await _service.CheckAsync();
        _backend.Download = (_, _) => throw new InvalidDataException();
        await _service.DownloadAsync();
        await _service.InstallAsync();
        await _service.DownloadAsync();
        Assert.Equal(UpdatePhase.VerificationFailed, _service.Current.Phase);
        Assert.Empty(_backend.Installs);
        Assert.Single(_backend.Downloads);
        await _service.CheckAsync();
        Assert.Equal(UpdatePhase.Available, _service.Current.Phase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedHandoffDiscardsPackageAndPreservesFailureReason(bool invalid)
    {
        await _service.CheckAsync();
        await _service.DownloadAsync();
        _backend.Install = _ => invalid ? throw new InvalidDataException() : throw new IOException();
        await _service.InstallAsync();
        await _service.InstallAsync();
        Assert.Equal(invalid ? UpdatePhase.VerificationFailed : UpdatePhase.InstallFailed, _service.Current.Phase);
        Assert.Equal(1, _backend.Package.Disposals);
        Assert.Single(_backend.Installs);
        await _service.CheckAsync();
        Assert.Equal(UpdatePhase.Available, _service.Current.Phase);
    }

    [Fact]
    public async Task InstallBlockersPreserveTheSameVerifiedPackageUntilUserRetries()
    {
        await _service.CheckAsync();
        await _service.DownloadAsync();
        var ready = _service.Current;
        Assert.Equal(UpdatePhase.Ready, ready.Phase);
        foreach (var reason in new[] { UpdateBlocker.Diagnostics, UpdateBlocker.FileInUse })
        {
            _backend.Install = _ => throw new UpdateBlockedException(reason);
            await _service.InstallAsync();
            await _service.CheckAsync();
            await _service.DownloadAsync();
            Assert.Equal(ready with { BlockedBy = reason }, _service.Current);
            Assert.Equal(0, _backend.Package.Disposals);
        }

        _backend.Install = null;
        await _service.InstallAsync();
        Assert.Equal(UpdatePhase.Restarting, _service.Current.Phase);
        Assert.Null(_service.Current.BlockedBy);
        Assert.Equal(1, _backend.Checks);
        Assert.Single(_backend.Downloads);
        Assert.Equal(3, _backend.Installs.Count);
        Assert.All(_backend.Installs, attempt => Assert.Equal((_backend.Package.ArchivePath, _backend.Release), attempt));
        Assert.Equal(1, _backend.Package.Disposals);
    }

    [Fact]
    public async Task FailedReverificationAfterAnInstallBlockReleasesTheInvalidPackage()
    {
        await _service.CheckAsync();
        await _service.DownloadAsync();
        _backend.Install = _ => throw new UpdateBlockedException(UpdateBlocker.FileInUse);
        await _service.InstallAsync();
        Assert.Equal(UpdateBlocker.FileInUse, _service.Current.BlockedBy);

        _backend.Install = _ => throw new InvalidDataException();
        await _service.InstallAsync();
        Assert.Equal(UpdatePhase.VerificationFailed, _service.Current.Phase);
        Assert.Null(_service.Current.BlockedBy);
        Assert.Equal(1, _backend.Package.Disposals);
        await _service.InstallAsync();
        Assert.Equal(2, _backend.Installs.Count);
        await _service.CheckAsync();
        Assert.Equal(UpdatePhase.Available, _service.Current.Phase);
    }

    [Fact]
    public async Task ExitingWhileAFileIsInUseReleasesTheRetainedDownload()
    {
        await _service.CheckAsync();
        await _service.DownloadAsync();
        _backend.Install = _ => throw new UpdateBlockedException(UpdateBlocker.FileInUse);
        await _service.InstallAsync();
        Assert.Equal(0, _backend.Package.Disposals);
        await _service.DisposeAsync();
        Assert.Equal(1, _backend.Package.Disposals);
    }

    [Fact]
    public async Task ConfirmedHandoffRunsOnceAndReleasesPackageOnlyAfterInstallerReturns()
    {
        await _service.CheckAsync();
        await _service.DownloadAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _backend.Install = token =>
        {
            started.SetResult();
            return finish.Task.WaitAsync(token);
        };
        var install = _service.InstallAsync();
        await started.Task.WaitAsync(Timeout);
        Assert.Equal(UpdatePhase.Installing, _service.Current.Phase);
        Assert.Equal(0, _backend.Package.Disposals);
        Assert.Same(install, _service.InstallAsync());
        _service.Cancel();
        finish.SetResult();
        await install.WaitAsync(Timeout);
        await _service.CheckAsync();
        await _service.InstallAsync();
        Assert.Equal(UpdatePhase.Restarting, _service.Current.Phase);
        Assert.Equal((_backend.Package.ArchivePath, _backend.Release), Assert.Single(_backend.Installs));
        Assert.Equal(1, _backend.Checks);
        Assert.Equal(1, _backend.Package.Disposals);
    }

    [Fact]
    public void StartupCheckDefaultsOnButUnreadableOrInvalidPreferencesFailClosed()
    {
        var path = Path.Combine(_directory, "update-check.txt");
        var store = new UpdatePreferenceStore(path);
        Assert.True(store.CheckOnStartup());
        Assert.True(store.TrySave(false));
        Assert.False(new UpdatePreferenceStore(path).CheckOnStartup());
        Assert.True(store.TrySave(true));
        Assert.True(new UpdatePreferenceStore(path).CheckOnStartup());
        File.WriteAllText(path, "invalid");
        Assert.False(store.CheckOnStartup());
        var blocked = new UpdatePreferenceStore(_directory);
        Assert.False(blocked.CheckOnStartup());
        Assert.False(blocked.TrySave(true));
    }

    [Fact]
    public void DownloadedUpdateCleansOnlyItsOwnArchiveAndToleratesLockedFiles()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "update.zip");
        var other = Path.Combine(_directory, "other.zip");
        File.WriteAllText(other, "other");
        var package = new DownloadedUpdate(path);
        Assert.Equal(path, package.ArchivePath);
        using (File.Create(path))
        {
            package.Dispose();
            Assert.True(File.Exists(path));
        }
        package.Dispose();
        package.Dispose();
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(other));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        await _service.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private sealed class Package : IDownloadedUpdate
    {
        public string ArchivePath => "verified.zip";
        public int Disposals { get; private set; }
        public void Dispose() => Disposals++;
    }

    private sealed class Backend : IUpdateSource, IUpdateInstaller
    {
        public string Name => "Test source";
        public bool IsSupported { get; set; } = true;
        public UpdateRelease Release { get; set; } = new(new Version(1, 2, 0), "Notes", 100,
            new string('a', 64), new Uri("https://example.invalid/update.zip"));
        public Package Package { get; } = new();
        public int Checks { get; private set; }
        public List<UpdateRelease> Downloads { get; } = [];
        public List<(string, UpdateRelease)> Installs { get; } = [];
        public Func<CancellationToken, Task>? Check { get; set; }
        public Func<IProgress<long>, CancellationToken, Task>? Download { get; set; }
        public Func<CancellationToken, Task>? Install { get; set; }

        public async Task<UpdateRelease> GetLatestAsync(CancellationToken cancellationToken)
        {
            Checks++;
            if (Check is not null) await Check(cancellationToken);
            return Release;
        }

        public async Task<IDownloadedUpdate> DownloadAsync(
            UpdateRelease release, IProgress<long> bytesReceived, CancellationToken cancellationToken)
        {
            Downloads.Add(release);
            if (Download is not null) await Download(bytesReceived, cancellationToken);
            return Package;
        }

        public Task StartAsync(string archivePath, UpdateRelease release, CancellationToken cancellationToken)
        {
            Installs.Add((archivePath, release));
            return Install?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }
    }
}
