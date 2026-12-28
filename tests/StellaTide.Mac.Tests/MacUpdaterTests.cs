using System.Net;
using System.Security.Cryptography;
using StellaTide.Application.Updates;
using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac.Tests;

public sealed partial class MacUpdaterTests : IDisposable
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);
    private static readonly Version HostVersion = new(typeof(MacUpdater).Assembly.GetName().Version!.ToString(3));
    // The migration build must hand off to 2.0.0. Once on stable, always exercise an actual upgrade.
    internal static readonly Version Newer = HostVersion.Major == 0
        ? new(2, 0, 0) : new(HostVersion.Major, HostVersion.Minor + 1, 0);
    private static readonly byte[] Payload = [1, 2, 3, 4];
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("StellaTide.Tests.MacUpdater.");
    private string Target => Path.Combine(_folder.FullName, $"StellaTide-Mac-{Newer}-arm64.zip");

    public void Dispose()
    {
        foreach (var file in _folder.GetFiles()) file.Delete();
        _folder.Delete();
    }

    [Theory]
    [InlineData("older")]
    [InlineData("same")]
    [InlineData("none")]
    public async Task CurrentOrMissingReleaseClearsAnEarlierOfferAndNeverDownloads(string scenario)
    {
        using var handler = new Handler(call => call == 1 ? ReleaseList(Newer) : scenario switch
        {
            "older" => ReleaseList(new Version(0, 0, 0)),
            "same" => ReleaseList(HostVersion),
            _ => new(HttpStatusCode.OK) { Content = new StringContent("[]") }
        });
        await using var updater = Create(handler);
        await updater.DownloadAsync();
        Assert.Equal(0, handler.Requests);
        await updater.CheckAsync();
        Assert.Equal(UpdateStage.Available, updater.State.Stage);
        await updater.CheckAsync();
        Assert.Equal(new UpdateState(UpdateStage.Current), updater.State);
        await updater.DownloadAsync();
        Assert.Equal(2, handler.Requests);
        Assert.Null(updater.FinderPath);
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, nameof(UpdateStage.Denied))]
    [InlineData(HttpStatusCode.TooManyRequests, nameof(UpdateStage.RateLimited))]
    [InlineData(HttpStatusCode.ServiceUnavailable, nameof(UpdateStage.NetworkError))]
    [InlineData(HttpStatusCode.OK, nameof(UpdateStage.InvalidRelease))]
    public async Task FailedCheckRequiresANewCheckBeforeDownloading(HttpStatusCode status, string expected)
    {
        using var handler = new Handler(call => call == 2
            ? new(status) { Content = new StringContent("invalid metadata") }
            : ReleaseList(Newer));
        await using var updater = Create(handler);
        await updater.CheckAsync();
        await updater.CheckAsync();
        Assert.Equal(expected, updater.State.Stage.ToString());
        Assert.Null(updater.State.Release);
        Assert.Null(updater.BrowserDownload);
        await updater.DownloadAsync();
        Assert.Equal(2, handler.Requests);
        await updater.CheckAsync();
        Assert.Equal(UpdateStage.Available, updater.State.Stage);
        Assert.Equal(Newer, updater.State.Release!.Version);
    }

    [Fact]
    public async Task RequestsDuringACheckShareTheWorkerAndCannotStartADownload()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(async (_, token) =>
        {
            started.TrySetResult();
            await resume.Task.WaitAsync(token);
            return ReleaseList(Newer);
        });
        await using var updater = Create(handler);
        var stages = new List<UpdateStage>();
        updater.Changed += () => stages.Add(updater.State.Stage);
        var check = updater.CheckAsync();
        await started.Task.WaitAsync(WaitLimit);
        Assert.Equal(UpdateStage.Checking, updater.State.Stage);
        Assert.Same(check, updater.CheckAsync());
        Assert.Same(check, updater.DownloadAsync());
        Assert.Same(check, updater.RestartAsync());
        updater.CancelDownload();
        resume.SetResult();
        await check.WaitAsync(WaitLimit);
        Assert.Equal([UpdateStage.Checking, UpdateStage.Available], stages);
        Assert.Equal(1, handler.Requests);
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public async Task QuitWaitsForACancelledCheckAndSuppressesItsResult()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(async (_, token) =>
        {
            started.TrySetResult();
            using var registration = token.Register(() => cancelling.TrySetResult());
            // Simulate a reply already in flight when shutdown cancelled the request.
            await finish.Task.WaitAsync(WaitLimit, CancellationToken.None);
            return ReleaseList(Newer);
        });
        await using var updater = Create(handler);
        var stages = new List<UpdateStage>();
        updater.Changed += () => stages.Add(updater.State.Stage);
        var check = updater.CheckAsync();
        await started.Task.WaitAsync(WaitLimit);
        var shutdown = updater.DisposeAsync().AsTask();
        try
        {
            await cancelling.Task.WaitAsync(WaitLimit);
            Assert.False(shutdown.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
        }
        await shutdown.WaitAsync(WaitLimit);
        Assert.True(check.IsCompletedSuccessfully);
        Assert.Equal([UpdateStage.Checking], stages);
        Assert.Null(updater.FinderPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedDownloadRetainsTheOfferAndCanRetryDirectly(bool corrupt)
    {
        using var handler = new Handler(call => call switch
        {
            1 => ReleaseList(Newer),
            2 => corrupt ? Download([4, 3, 2, 1]) : new(HttpStatusCode.ServiceUnavailable),
            3 when !corrupt => new(HttpStatusCode.ServiceUnavailable),
            _ => Download(Payload)
        });
        await using var updater = Create(handler);
        await updater.CheckAsync();
        var offer = updater.State.Release;
        await updater.DownloadAsync();
        await updater.RestartAsync();
        Assert.Equal(new UpdateState(corrupt ? UpdateStage.VerificationFailed : UpdateStage.NetworkError, offer),
            updater.State);
        Assert.Equal(corrupt ? null : offer!.DownloadUri, updater.BrowserDownload);
        Assert.Equal(corrupt ? 2 : 3, handler.Requests);
        Assert.Null(updater.FinderPath);
        Assert.Empty(_folder.GetFileSystemInfos());
        await updater.DownloadAsync();
        Assert.Equal(UpdateStage.Downloaded, updater.State.Stage);
        Assert.Equal(corrupt ? 3 : 4, handler.Requests);
        Assert.Null(updater.BrowserDownload);
        Assert.Null(updater.FinderPath);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target));
    }

    [Fact]
    public async Task BrokenResponseStreamIsADownloadErrorAndNotADiskFailure()
    {
        using var handler = new Handler(call => call == 1 ? ReleaseList(Newer) :
            new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedTransfer()) });
        await using var updater = Create(handler);
        await updater.CheckAsync();
        var offer = updater.State.Release;
        Assert.Null(updater.BrowserDownload);
        await updater.DownloadAsync().WaitAsync(WaitLimit);
        Assert.Equal(new UpdateState(UpdateStage.NetworkError, offer), updater.State);
        Assert.Equal(3, handler.Requests);
        Assert.Equal($"https://github.com/XingHaiHuShen/StellaTide/releases/download/mac-v{Newer}/{MacGitHubUpdates.Package(Newer)}",
            updater.BrowserDownload?.OriginalString);
        Assert.Null(updater.FinderPath);
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetriesOnceFromTheFirstMissingByteEvenWithoutContentLength(bool reset)
    {
        using var handler = new Handler(call =>
        {
            if (call == 1) return ReleaseList(Newer);
            if (call == 2)
            {
                if (reset) return new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedTransfer()) };
                var shortBody = Download(Payload[..2]);
                shortBody.Content.Headers.ContentLength = null;
                return shortBody;
            }

            var tail = Download(Payload[2..]);
            tail.StatusCode = HttpStatusCode.PartialContent;
            tail.Content.Headers.ContentRange = new(2, 3, 4);
            return tail;
        });
        await using var updater = Create(handler);
        var states = new List<UpdateState>();
        updater.Changed += () => states.Add(updater.State);
        await updater.CheckAsync();
        await updater.DownloadAsync().WaitAsync(WaitLimit);
        Assert.Equal(50, Assert.Single(states, s => s.Reconnecting).Percent);
        Assert.Equal(UpdateStage.Downloaded, updater.State.Stage);
        Assert.Null(updater.BrowserDownload);
        Assert.Equal(3, handler.Requests);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target));
    }

    [Fact]
    public async Task CancellingWhileReconnectingStopsTheSecondRequest()
    {
        using var handler = new Handler(call => call == 1 ? ReleaseList(Newer) :
            new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedTransfer()) });
        await using var updater = Create(handler);
        var cancelled = false;
        updater.Changed += () =>
        {
            if (!updater.State.Reconnecting) return;
            updater.CancelDownload();
            cancelled = true;
        };
        await updater.CheckAsync();
        await updater.DownloadAsync().WaitAsync(WaitLimit);
        Assert.True(cancelled);
        Assert.Equal(UpdateStage.Available, updater.State.Stage);
        Assert.Equal(2, handler.Requests);
        Assert.Null(updater.BrowserDownload);
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public async Task TimeoutBeforeTheFirstByteRestartsTheDownloadOnce()
    {
        using var handler = new Handler(call => call switch
        {
            1 => ReleaseList(Newer),
            2 => throw new OperationCanceledException(),
            _ => Download(Payload)
        });
        await using var updater = Create(handler);
        var states = new List<UpdateState>();
        updater.Changed += () => states.Add(updater.State);
        await updater.CheckAsync();
        await updater.DownloadAsync().WaitAsync(WaitLimit);
        Assert.Null(Assert.Single(states, s => s.Reconnecting).Percent);
        Assert.Equal(UpdateStage.Downloaded, updater.State.Stage);
        Assert.Equal(3, handler.Requests);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task HonorsPermanentFailuresAndRetryAfter(HttpStatusCode code)
    {
        using var handler = new Handler(call =>
        {
            if (call == 1) return ReleaseList(Newer);
            var response = new HttpResponseMessage(code);
            if (code == HttpStatusCode.ServiceUnavailable) response.Headers.RetryAfter = new(TimeSpan.FromMinutes(5));
            return response;
        });
        await using var updater = Create(handler);
        await updater.CheckAsync();
        await updater.DownloadAsync().WaitAsync(WaitLimit);
        Assert.Equal(UpdateStage.NetworkError, updater.State.Stage);
        Assert.Equal(2, handler.Requests);
        Assert.Equal(updater.State.Release!.DownloadUri, updater.BrowserDownload);
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public async Task QuarantineFailureRemainsASaveError()
    {
        using var handler = new Handler(call => call == 1 ? ReleaseList(Newer) : Download(Payload));
        await using var updater = Create(handler, (_, _, _) => throw new IOException("synthetic private path"));
        await updater.CheckAsync();
        await updater.DownloadAsync();
        Assert.Equal(UpdateStage.SaveFailed, updater.State.Stage);
        Assert.Null(updater.BrowserDownload);
        Assert.Equal(2, handler.Requests);
        Assert.Null(updater.FinderPath);
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public async Task CancellingDuringQuarantineDoesNotPublishOrRevealTheFile()
    {
        using var handler = new Handler(call => call == 1 ? ReleaseList(Newer) : Download(Payload));
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var updater = Create(handler, (temporary, target, token) =>
        {
            saving.SetResult();
            if (!token.WaitHandle.WaitOne(WaitLimit)) throw new TimeoutException();
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target);
        });
        await updater.CheckAsync();
        var download = updater.DownloadAsync();
        await saving.Task.WaitAsync(WaitLimit);
        updater.CancelDownload();
        await download.WaitAsync(WaitLimit);
        Assert.Equal(UpdateStage.Available, updater.State.Stage);
        Assert.Null(updater.FinderPath);
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public async Task AFileCreatedDuringTransferSurvivesAndManualInstallUsesTheRetriedZip()
    {
        using var handler = new Handler(call => call is 1 or 4 ? ReleaseList(Newer) : Download(Payload));
        var attempts = new List<string>();
        await using var updater = Create(handler, (temporary, target, _) =>
        {
            // Simulate another download winning the name after the initial existence check.
            if (!File.Exists(Target)) File.WriteAllText(Target, "original");
            File.Move(temporary, target);
        }, (_, zip, _) =>
        {
            attempts.Add(zip);
            return Task.FromResult(new InstallResult(UpdateStage.ManualInstall, Issue: InstallIssue.Location));
        });
        await updater.CheckAsync();
        await updater.DownloadAsync();
        Assert.Equal(UpdateStage.SaveFailed, updater.State.Stage);
        Assert.Null(updater.FinderPath);
        Assert.Equal(Target, Assert.Single(_folder.GetFiles()).FullName);
        await updater.DownloadAsync();
        Assert.Equal(UpdateStage.Downloaded, updater.State.Stage);
        Assert.Null(updater.FinderPath);
        Assert.Empty(attempts);
        var verified = Assert.Single(_folder.GetFiles(), file => file.FullName != Target).FullName;
        Assert.EndsWith(".zip", verified, StringComparison.Ordinal);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(verified));
        Assert.Equal("original", await File.ReadAllTextAsync(Target));
        Assert.Equal(2, _folder.GetFiles().Length);
        await updater.DownloadAsync();
        Assert.Equal(3, handler.Requests);
        await updater.RestartAsync();
        Assert.Equal(UpdateStage.ManualInstall, updater.State.Stage);
        Assert.Equal(InstallIssue.Location, updater.State.Issue);
        Assert.Equal(verified, updater.FinderPath);
        await updater.DownloadAsync();
        await updater.RestartAsync();
        Assert.Equal(3, handler.Requests);
        Assert.Equal(verified, Assert.Single(attempts));
        Assert.Equal(verified, updater.FinderPath);
        await updater.CheckAsync();
        Assert.Equal(UpdateStage.Available, updater.State.Stage);
        Assert.Equal(InstallIssue.None, updater.State.Issue);
        Assert.Null(updater.FinderPath);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CancelOrQuitCleansUpAnInProgressTransferWithoutRevealingIt(bool quit, bool resetOnCancel)
    {
        using var stream = new PausedTransfer(resetOnCancel);
        using var handler = new Handler(call => call switch
        {
            1 => ReleaseList(Newer),
            2 => new(HttpStatusCode.OK) { Content = new StreamContent(stream) },
            _ => Download(Payload)
        });
        await using var updater = Create(handler);
        int changes = 0;
        updater.Changed += () => changes++;
        await updater.CheckAsync();
        var offered = updater.State;
        Assert.Equal(UpdateStage.Available, offered.Stage);
        var download = updater.DownloadAsync();
        await stream.Paused.Task.WaitAsync(WaitLimit);
        Assert.Equal(new UpdateState(UpdateStage.Downloading, offered.Release, 50), updater.State);
        Assert.Equal(".part", Assert.Single(_folder.GetFiles()).Extension);
        Assert.Same(download, updater.DownloadAsync());
        Assert.Same(download, updater.CheckAsync());
        Assert.Same(download, updater.RestartAsync());
        Assert.Null(updater.FinderPath);
        var before = changes;
        if (quit)
        {
            await updater.DisposeAsync().AsTask().WaitAsync(WaitLimit);
            Assert.True(download.IsCompletedSuccessfully);
        }
        else
        {
            updater.CancelDownload();
            await download.WaitAsync(WaitLimit);
        }
        Assert.Null(updater.FinderPath);
        Assert.Null(updater.BrowserDownload);
        Assert.Empty(_folder.GetFileSystemInfos());
        Assert.Equal(2, handler.Requests);
        if (quit)
        {
            await updater.CheckAsync();
            await updater.DownloadAsync();
            await updater.RestartAsync();
            Assert.Equal(2, handler.Requests);
            Assert.Equal(before, changes);
        }
        else
        {
            Assert.Equal(offered, updater.State);
            await updater.DownloadAsync();
            Assert.Equal(UpdateStage.Downloaded, updater.State.Stage);
            Assert.Null(updater.FinderPath);
            Assert.Equal(Payload, await File.ReadAllBytesAsync(Target));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartRequiresExplicitActionAndClosesCommandsAfterSuccessOrRecovery(bool recovery)
    {
        using var handler = new Handler(call => call == 1 ? ReleaseList(Newer) : Download(Payload));
        var started = new TaskCompletionSource<(UpdateRelease Release, string Zip, CancellationToken Token)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        await using var updater = Create(handler, install: async (release, zip, token) =>
        {
            Interlocked.Increment(ref attempts);
            started.TrySetResult((release, zip, token));
            await finish.Task.WaitAsync(WaitLimit, token);
            return recovery
                ? new InstallResult(UpdateStage.RecoveryRequired, _folder.FullName, InstallIssue.Launch)
                : new InstallResult(UpdateStage.Installed);
        });
        await updater.RestartAsync().WaitAsync(WaitLimit);
        await updater.CheckAsync();
        var offer = updater.State.Release;
        await updater.RestartAsync().WaitAsync(WaitLimit);
        await updater.DownloadAsync();
        Assert.Equal(UpdateStage.Downloaded, updater.State.Stage);
        Assert.Null(updater.FinderPath);
        Assert.Equal(0, attempts);

        var stages = new List<UpdateStage>();
        updater.Changed += () => stages.Add(updater.State.Stage);
        var restart = updater.RestartAsync();
        var request = await started.Task.WaitAsync(WaitLimit);
        Assert.Same(offer, request.Release);
        Assert.Equal(Newer, request.Release.Version);
        Assert.True(request.Release.Version > HostVersion);
        MacGitHubUpdates.ValidateSource(request.Release);
        Assert.Equal(Target, request.Zip);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(request.Zip));
        Assert.Equal(UpdateStage.Installing, updater.State.Stage);
        Assert.Null(updater.FinderPath);
        Assert.Same(restart, updater.RestartAsync());
        Assert.Same(restart, updater.CheckAsync());
        Assert.Same(restart, updater.DownloadAsync());
        updater.CancelDownload();
        Assert.False(request.Token.IsCancellationRequested);
        finish.SetResult();
        await restart.WaitAsync(WaitLimit);

        await updater.CheckAsync();
        await updater.DownloadAsync();
        await updater.RestartAsync();
        var final = recovery ? UpdateStage.RecoveryRequired : UpdateStage.Installed;
        Assert.Equal([UpdateStage.Installing, final], stages);
        Assert.Equal(final, updater.State.Stage);
        Assert.Equal(recovery ? InstallIssue.Launch : InstallIssue.None, updater.State.Issue);
        Assert.Equal(recovery ? _folder.FullName : null, updater.FinderPath);
        Assert.Equal(1, attempts);
        Assert.Equal(2, handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedInstallVerificationHidesTheFileAndRequiresAnotherDownload(bool throws)
    {
        using var handler = new Handler(call => call == 1 ? ReleaseList(Newer) : Download(Payload));
        var attempts = new List<string>();
        await using var updater = Create(handler, install: (_, zip, _) =>
        {
            attempts.Add(zip);
            if (attempts.Count > 1) return Task.FromResult(new InstallResult(UpdateStage.Installed));
            if (throws) throw new IOException("synthetic-private-path");
            return Task.FromResult(new InstallResult(UpdateStage.VerificationFailed));
        });
        await updater.CheckAsync();
        await updater.DownloadAsync();
        await updater.RestartAsync();
        Assert.Equal(UpdateStage.VerificationFailed, updater.State.Stage);
        Assert.Null(updater.FinderPath);
        Assert.DoesNotContain("synthetic-private-path", updater.State.ToString());
        await updater.RestartAsync();
        Assert.Equal(Target, Assert.Single(attempts));
        await updater.DownloadAsync();
        await updater.RestartAsync();
        Assert.Equal(UpdateStage.Installed, updater.State.Stage);
        Assert.Equal(3, handler.Requests);
        Assert.Equal(2, attempts.Count);
        Assert.NotEqual(Target, attempts[1]);
    }

    [Fact]
    public async Task RecheckingCannotPairANewerOfferWithThePreviousZip()
    {
        var newer = new Version(Newer.Major, Newer.Minor, Newer.Build + 1);
        using var handler = new Handler(call => call switch
        {
            1 => ReleaseList(Newer),
            2 => Download(Payload),
            _ => ReleaseList(newer)
        });
        await using var updater = Create(handler);
        await updater.CheckAsync();
        await updater.DownloadAsync();
        await updater.CheckAsync();
        await updater.RestartAsync();
        Assert.Equal(UpdateStage.Available, updater.State.Stage);
        Assert.Equal(newer, updater.State.Release!.Version);
        Assert.Null(updater.FinderPath);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnsupportedLocationValidatesForFinderWithoutStoppingTheRunningApp(bool translocated)
    {
        using var handler = new Handler(call => call == 1 ? ReleaseList(Newer) : Download(Payload));
        var location = translocated ? InstallIssue.Translocated : InstallIssue.Location;
        int installs = 0, validations = 0;
        await using var updater = new MacUpdater(new(handler), () => _folder.FullName,
            (_, _, _) => { installs++; return Task.FromResult(new InstallResult(UpdateStage.Installed)); },
            checkLocation: () => location, prepareForFinder: (offer, path, issue, token) =>
            {
                Assert.Equal(Newer, offer.Version);
                Assert.Equal(Target, path);
                Assert.Equal(location, issue);
                token.ThrowIfCancellationRequested();
                validations++;
                if (!File.ReadAllBytes(path).SequenceEqual(Payload)) throw new InvalidDataException("private marker");
                return new(UpdateStage.ManualInstall, Issue: issue);
            });
        await updater.CheckAsync();
        await updater.DownloadAsync();
        var ready = updater.State;
        Assert.Equal(UpdateStage.Downloaded, ready.Stage);
        Assert.Equal(location, ready.Issue);
        Assert.Null(updater.FinderPath);
        await updater.RestartAsync();
        Assert.Same(ready, updater.State);
        Assert.Equal(0, validations);
        await updater.PrepareForFinderAsync();
        Assert.Equal(UpdateStage.ManualInstall, updater.State.Stage);
        Assert.Equal(Target, updater.FinderPath);
        Assert.Equal(1, validations);
        await File.WriteAllBytesAsync(Target, [0]);
        await updater.PrepareForFinderAsync();
        Assert.Equal(2, validations);
        Assert.Equal(UpdateStage.VerificationFailed, updater.State.Stage);
        Assert.DoesNotContain("private marker", updater.State.ToString());
        Assert.Null(updater.FinderPath);
        Assert.Equal(2, handler.Requests);
        Assert.Equal(0, installs);
    }

    [Fact]
    public async Task MovingAfterDownloadCannotStartAnUnsafeHandoff()
    {
        using var handler = new Handler(call => call == 1 ? ReleaseList(Newer) : Download(Payload));
        var location = InstallIssue.None;
        int installs = 0;
        await using var updater = new MacUpdater(new(handler), () => _folder.FullName,
            (_, _, _) => { installs++; return Task.FromResult(new InstallResult(UpdateStage.Installed)); },
            checkLocation: () => location);
        await updater.CheckAsync();
        await updater.DownloadAsync();
        Assert.Equal(InstallIssue.None, updater.State.Issue);
        await updater.PrepareForFinderAsync();
        Assert.Null(updater.FinderPath);
        location = InstallIssue.Location;
        await updater.RestartAsync();
        Assert.Equal(0, installs);
        Assert.Equal(UpdateStage.Downloaded, updater.State.Stage);
        Assert.Equal(InstallIssue.Location, updater.State.Issue);
        Assert.Null(updater.FinderPath);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target));
    }

    [Fact]
    public async Task QuitWaitsForInstallerCleanupAndRejectsALateManualFallback()
    {
        using var handler = new Handler(call => call == 1 ? ReleaseList(Newer) : Download(Payload));
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var updater = Create(handler, install: async (_, _, token) =>
        {
            started.SetResult(token);
            await cleanup.Task.WaitAsync(WaitLimit, CancellationToken.None);
            return new InstallResult(UpdateStage.ManualInstall);
        });
        await updater.CheckAsync();
        await updater.DownloadAsync();
        var stages = new List<UpdateStage>();
        updater.Changed += () => stages.Add(updater.State.Stage);
        var restart = updater.RestartAsync();
        var token = await started.Task.WaitAsync(WaitLimit);
        var shutdown = updater.DisposeAsync().AsTask();
        try
        {
            Assert.True(token.IsCancellationRequested);
            Assert.False(shutdown.IsCompleted);
        }
        finally
        {
            cleanup.TrySetResult();
        }
        await shutdown.WaitAsync(WaitLimit);
        Assert.True(restart.IsCompletedSuccessfully);
        Assert.Equal([UpdateStage.Installing], stages);
        Assert.Null(updater.FinderPath);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target));
    }

    [Fact]
    public async Task QuitKeepsTheZipButNeitherTheOldNorTheNextInstanceCanInstallIt()
    {
        var attempts = 0;
        Task<InstallResult> Install(UpdateRelease release, string zip, CancellationToken token)
        {
            attempts++;
            return Task.FromResult(new InstallResult(UpdateStage.Installed));
        }

        using var handler = new Handler(call => call == 1 ? ReleaseList(Newer) : Download(Payload));
        await using var updater = Create(handler, install: Install);
        await updater.CheckAsync();
        await updater.DownloadAsync();
        Assert.Equal(UpdateStage.Downloaded, updater.State.Stage);
        await updater.DisposeAsync();
        await updater.RestartAsync();
        Assert.Null(updater.FinderPath);

        using var fresh = new Handler(_ => ReleaseList(Newer));
        await using var reopened = Create(fresh, install: Install);
        await reopened.CheckAsync();
        await reopened.RestartAsync();
        Assert.Equal(UpdateStage.Available, reopened.State.Stage);
        Assert.Null(reopened.FinderPath);
        Assert.Equal(0, attempts);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target));
    }

    private MacUpdater Create(Handler handler, Action<string, string, CancellationToken>? commit = null,
        Func<UpdateRelease, string, CancellationToken, Task<InstallResult>>? install = null) =>
        new(new MacGitHubUpdates(handler, commit), () => _folder.FullName,
            install ?? ((_, _, _) => Task.FromResult(new InstallResult(UpdateStage.ManualInstall))));

    private static HttpResponseMessage Download(byte[] data) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };

    private static HttpResponseMessage ReleaseList(Version version)
    {
        const string releases = "https://github.com/XingHaiHuShen/StellaTide/releases";
        var preview = version.Major == 0;
        var name = preview ? $"StellaTide-Mac-Preview-{version}-arm64.zip" : $"StellaTide-Mac-{version}-arm64.zip";
        var json = $$"""
            [{"tag_name":"mac-v{{version}}","draft":false,"prerelease":{{(preview ? "true" : "false")}},
              "html_url":"{{releases}}/tag/mac-v{{version}}",
              "assets":[{"name":"{{name}}","state":"uploaded","size":{{Payload.Length}},
                "digest":"sha256:{{Convert.ToHexStringLower(SHA256.HashData(Payload))}}",
                "browser_download_url":"{{releases}}/download/mac-v{{version}}/{{name}}"}]}]
            """;
        return new(HttpStatusCode.OK) { Content = new StringContent(json) };
    }

    private sealed class Handler(Func<int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _requests;
        internal int Requests => Volatile.Read(ref _requests);
        internal Handler(Func<int, HttpResponseMessage> respond) : this((call, _) => Task.FromResult(respond(call))) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(Interlocked.Increment(ref _requests), cancellationToken);
    }

    private sealed class InterruptedTransfer() : MemoryStream(Payload, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == 0 ? base.ReadAsync(buffer[..(Payload.Length / 2)], cancellationToken) :
                throw new IOException("synthetic connection reset");
    }

    private sealed class PausedTransfer(bool resetOnCancel) : MemoryStream(Payload, writable: false)
    {
        internal TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0) return await base.ReadAsync(buffer[..(Payload.Length / 2)], cancellationToken);
            Paused.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            }
            catch (OperationCanceledException) when (resetOnCancel)
            {
                throw new IOException("Connection closed during cancellation.");
            }
        }
    }
}
