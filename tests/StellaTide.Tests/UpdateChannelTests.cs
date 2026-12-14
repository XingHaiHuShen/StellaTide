using StellaTide.Application.Updates;

namespace StellaTide.Tests;

public sealed class UpdateChannelTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly Source _anonymous = new("Anonymous");
    private readonly Source _personal = new("Personal");
    private readonly string _token = Guid.NewGuid().ToString("N");

    private UpdateService CreateService(Store store) =>
        new(_anonymous, _anonymous, new Version(1, 2, 0), new PersonalUpdateChannel(_personal, store));

    [Fact]
    public async Task VerificationEnablesPersonalChannelAndReusesItsReleaseWithoutAnotherCheck()
    {
        var store = new Store();
        await using var service = CreateService(store);
        Assert.False(service.TrySelectChannel(UpdateChannel.GitHubPersonal));

        Assert.Null(await service.VerifyAndSaveAsync(_token));

        Assert.Equal(_token, Assert.Single(_personal.Queries));
        Assert.Empty(_anonymous.Queries);
        Assert.Equal(1, store.Saves);
        Assert.Equal(_token, store.Token);
        Assert.True(store.UsePersonal);
        Assert.Equal(new UpdateAccess(true, UpdateChannel.GitHubPersonal, Verified: true), service.Current.Access);
        Assert.Equal(UpdatePhase.Available, service.Current.Phase);
        Assert.Same(_personal.Release, service.Current.Release);
    }

    [Theory]
    [InlineData(nameof(UpdateQueryFailure.InvalidToken))]
    [InlineData(nameof(UpdateQueryFailure.Unverified))]
    [InlineData(nameof(UpdateQueryFailure.RateLimited))]
    [InlineData(nameof(UpdateQueryFailure.SaveFailed))]
    public async Task FailedReplacementKeepsPreviousCredentialAndReleaseWithoutFallback(string reason)
    {
        var store = new Store(_token);
        await using var service = CreateService(store);
        await service.CheckAsync();
        var previous = service.Current;
        var candidate = Guid.NewGuid().ToString("N");
        var failure = Enum.Parse<UpdateQueryFailure>(reason);
        _personal.Release = _personal.Release with { Version = new Version(1, 2, 2) };
        store.FailSave = failure == UpdateQueryFailure.SaveFailed;
        if (!store.FailSave) _personal.QueryError = new UpdateQueryException(failure);

        Assert.Equal(new UpdateProblem(failure), await service.VerifyAndSaveAsync(candidate));

        Assert.Equal([_token, candidate], _personal.Queries);
        Assert.Empty(_anonymous.Queries);
        Assert.Equal(store.FailSave ? 1 : 0, store.Saves);
        Assert.Equal(_token, store.Token);
        Assert.True(store.UsePersonal);
        Assert.Equal(previous, service.Current);
    }

    [Theory]
    [InlineData("close")]
    [InlineData("cancel")]
    [InlineData("exit")]
    public async Task BusyVerificationIsRejectedAndLateSuccessCannotSaveAfterCancellationOrExit(string action)
    {
        var store = new Store();
        await using var service = CreateService(store);
        await service.CheckAsync();
        var previous = service.Current;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _personal.BeforeQuery = () =>
        {
            started.SetResult();
            return finish.Task.WaitAsync(Timeout);
        };
        var verification = service.VerifyAndSaveAsync(_token);
        await started.Task.WaitAsync(Timeout);
        Assert.Equal(UpdatePhase.VerifyingToken, service.Current.Phase);
        Assert.Equal(new UpdateProblem(UpdateQueryFailure.Busy),
            await service.VerifyAndSaveAsync(Guid.NewGuid().ToString("N")).WaitAsync(Timeout));
        Assert.False(service.TryRemoveToken());
        if (action == "close") service.CancelVerification();
        if (action == "cancel") service.Cancel();
        var stopped = action == "exit" ? service.DisposeAsync().AsTask() : Task.CompletedTask;
        finish.SetResult();

        Assert.Equal(new UpdateProblem(UpdateQueryFailure.Cancelled), await verification.WaitAsync(Timeout));
        await stopped.WaitAsync(Timeout);
        Assert.Equal(_token, Assert.Single(_personal.Queries));
        Assert.Equal(0, store.Saves);
        Assert.Equal(previous, service.Current);
    }

    [Fact]
    public async Task DismissingAnEditorDoesNotCancelARegularUpdateCheck()
    {
        await using var service = CreateService(new Store(_token));
        _personal.BeforeQuery = () => { service.CancelVerification(); return Task.CompletedTask; };
        await service.CheckAsync();
        Assert.Equal(UpdatePhase.Available, service.Current.Phase);
    }

    [Theory]
    [InlineData(nameof(UpdateQueryFailure.InvalidToken))]
    [InlineData(nameof(UpdateQueryFailure.Unverified))]
    [InlineData(nameof(UpdateQueryFailure.Unreadable))]
    public async Task UnusableSavedCredentialFallsBackOnceAndNextCheckRetriesPersonal(string reason)
    {
        var failure = Enum.Parse<UpdateQueryFailure>(reason);
        var store = new Store(_token) { Unreadable = failure == UpdateQueryFailure.Unreadable };
        await using var service = CreateService(store);
        _personal.QueryError = new UpdateQueryException(failure);
        await service.CheckAsync();

        Assert.Equal(1, store.Reads);
        if (store.Unreadable) Assert.Empty(_personal.Queries);
        else Assert.Equal(_token, Assert.Single(_personal.Queries));
        Assert.Null(Assert.Single(_anonymous.Queries));
        Assert.Same(_anonymous.Release, service.Current.Release);
        Assert.Equal(new UpdateAccess(true, UpdateChannel.GitHubPersonal, Fallback: failure), service.Current.Access);
        Assert.Equal(UpdateChannel.GitHubAnonymous, service.Current.Access!.Effective);
        Assert.True(store.UsePersonal);

        store.Unreadable = false;
        _personal.QueryError = null;
        await service.CheckAsync();
        Assert.Single(_anonymous.Queries);
        Assert.Same(_personal.Release, service.Current.Release);
        Assert.Equal(new UpdateAccess(true, UpdateChannel.GitHubPersonal, Verified: true), service.Current.Access);
    }

    [Fact]
    public async Task RateLimitedFallbackReportsBothFailuresAndAnonymousRetryTime()
    {
        var retryAt = DateTimeOffset.UnixEpoch.AddHours(1);
        await using var service = CreateService(new Store(_token));
        _personal.QueryError = new UpdateQueryException(UpdateQueryFailure.InvalidToken);
        _anonymous.QueryError = new UpdateQueryException(UpdateQueryFailure.RateLimited, retryAt);
        await service.CheckAsync();

        Assert.Equal(_token, Assert.Single(_personal.Queries));
        Assert.Null(Assert.Single(_anonymous.Queries));
        Assert.Equal(UpdatePhase.CheckFailed, service.Current.Phase);
        Assert.Equal(new UpdateAccess(true, UpdateChannel.GitHubPersonal, Fallback: UpdateQueryFailure.InvalidToken), service.Current.Access);
        Assert.Equal(UpdateChannel.GitHubAnonymous, service.Current.Access!.Effective);
        Assert.Equal(new UpdateProblem(UpdateQueryFailure.RateLimited, retryAt), service.Current.Problem);
    }

    [Theory]
    [InlineData(nameof(UpdateQueryFailure.RateLimited))]
    [InlineData(nameof(UpdateQueryFailure.Denied))]
    [InlineData(null)]
    public async Task QuotaDenialAndNetworkErrorsNeverRetryAnonymously(string? reason)
    {
        await using var service = CreateService(new Store(_token));
        _personal.QueryError = reason is null
            ? new HttpRequestException()
            : new UpdateQueryException(Enum.Parse<UpdateQueryFailure>(reason));
        await service.CheckAsync();

        Assert.Equal(_token, Assert.Single(_personal.Queries));
        Assert.Empty(_anonymous.Queries);
        Assert.Equal(UpdatePhase.CheckFailed, service.Current.Phase);
        Assert.Equal(UpdateChannel.GitHubPersonal, service.Current.Access!.Effective);
        Assert.Equal(reason, service.Current.Problem?.Failure.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadAndRetryUseOnlyTheSourceThatSuppliedTheRelease(bool fallback)
    {
        var store = new Store(_token);
        await using var service = CreateService(store);
        if (fallback) _personal.QueryError = new UpdateQueryException(UpdateQueryFailure.InvalidToken);
        var origin = fallback ? _anonymous : _personal;
        await service.CheckAsync();
        _personal.QueryError = null;
        origin.FailDownload = true;
        await service.DownloadAsync();
        Assert.Equal(UpdatePhase.DownloadFailed, service.Current.Phase);
        origin.FailDownload = false;
        await service.DownloadAsync();

        Assert.Equal(UpdatePhase.Ready, service.Current.Phase);
        Assert.Equal(1, store.Reads);
        Assert.Collection(origin.Downloads, r => Assert.Same(origin.Release, r), r => Assert.Same(origin.Release, r));
        Assert.Empty((fallback ? _personal : _anonymous).Downloads);
        Assert.False(service.TrySelectChannel(UpdateChannel.GitHubAnonymous));
        Assert.True(service.TryRemoveToken());
        Assert.Equal(UpdatePhase.Ready, service.Current.Phase);
        Assert.False(store.HasToken);
    }

    [Fact]
    public async Task SwitchingOrRemovingDiscardsOldResultsAndAnonymousChecksNeverDecrypt()
    {
        var store = new Store(_token);
        await using var service = CreateService(store);
        await service.CheckAsync();
        Assert.True(service.TrySelectChannel(UpdateChannel.GitHubAnonymous));
        Assert.False(store.UsePersonal);
        Assert.Equal(UpdatePhase.Idle, service.Current.Phase);
        Assert.Null(service.Current.Release);
        await service.DownloadAsync();
        await service.CheckAsync();
        Assert.Same(_anonymous.Release, service.Current.Release);
        Assert.Equal(1, store.Reads);
        Assert.True(service.TrySelectChannel(UpdateChannel.GitHubPersonal));
        await service.DownloadAsync();
        Assert.Empty(_anonymous.Downloads);
        Assert.Empty(_personal.Downloads);

        await service.CheckAsync();
        Assert.Same(_personal.Release, service.Current.Release);
        Assert.True(service.TryRemoveToken());
        Assert.Null(store.Token);
        Assert.False(service.TrySelectChannel(UpdateChannel.GitHubPersonal));
        Assert.Null(service.Current.Release);
        await service.CheckAsync();
        Assert.Equal(new UpdateAccess(false, UpdateChannel.GitHubAnonymous), service.Current.Access);
        Assert.Same(_anonymous.Release, service.Current.Release);
        Assert.Equal(2, store.Reads);
    }

    private sealed class Store(string? initial = null) : IUpdateTokenStore
    {
        public string? Token { get; private set; } = initial;
        public bool HasToken => Token is not null;
        public bool UsePersonal { get; private set; } = initial is not null;
        public bool Unreadable { get; set; }
        public bool FailSave { get; set; }
        public int Reads { get; private set; }
        public int Saves { get; private set; }

        public string? ReadToken()
        {
            Reads++;
            return Unreadable ? null : Token;
        }

        public bool TrySave(string token)
        {
            Saves++;
            if (FailSave) return false;
            Token = token;
            return TrySelect(true);
        }

        public bool TrySelect(bool personal)
        {
            if (personal && !HasToken) return false;
            UsePersonal = personal;
            return true;
        }

        public bool TryRemove()
        {
            Token = null;
            return TrySelect(false);
        }
    }

    private sealed class Source(string name) : IPersonalUpdateSource, IUpdateInstaller
    {
        public string Name { get; } = name;
        public bool IsSupported => true;
        public UpdateRelease Release { get; set; } = new(new Version(1, 2, 1), name, 100,
            new string('a', 64), new Uri("https://example.invalid/update.zip"));
        public List<string?> Queries { get; } = [];
        public List<UpdateRelease> Downloads { get; } = [];
        public Exception? QueryError { get; set; }
        public Func<Task>? BeforeQuery { get; set; }
        public bool FailDownload { get; set; }

        public Task<UpdateRelease> GetLatestAsync(CancellationToken cancellationToken) => QueryAsync(null);
        public Task<UpdateRelease> GetPersonalLatestAsync(string token, CancellationToken cancellationToken) =>
            QueryAsync(token);

        private async Task<UpdateRelease> QueryAsync(string? token)
        {
            Queries.Add(token);
            if (BeforeQuery is not null) await BeforeQuery();
            if (QueryError is not null) throw QueryError;
            return Release;
        }

        public Task<IDownloadedUpdate> DownloadAsync(
            UpdateRelease release, IProgress<long> bytesReceived, CancellationToken cancellationToken)
        {
            Downloads.Add(release);
            if (FailDownload) throw new TimeoutException();
            return Task.FromResult<IDownloadedUpdate>(new Package());
        }

        public Task StartAsync(string archivePath, UpdateRelease release, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class Package : IDownloadedUpdate
    {
        public string ArchivePath => "verified.zip";
        public void Dispose() { }
    }
}
