using System.Net;
using StellaTide.Application.Updates;
using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac.Tests;

public sealed partial class MacUpdaterTests
{
    private const string Saved = "ghp_Fixture";
    private const string Candidate = "github_pat_Replacement";

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(99)]
    public async Task DefaultAndUnknownPreferencesNeverReadOrDeleteCredentials(int choice)
    {
        var storage = new Storage { Choice = choice };
        using var handler = new ChannelHandler(_ => ReleaseList(Newer));
        await using var app = Open(handler, storage);
        app.SelectChannel(UpdateChannel.GitHubPersonal);
        await app.RemoveTokenAsync();
        await app.CheckAsync(atLaunch: true);
        Assert.Equal(new UpdateAccess(false, UpdateChannel.GitHubAnonymous), app.State.Access);
        Assert.Equal(UpdateStage.Available, app.State.Stage);
        Assert.Null(Assert.Single(handler.Credentials));
        Assert.Empty(storage.Interactions);
        Assert.Equal(0, storage.Writes);
        Assert.Equal(choice, storage.Choice);
    }

    [Fact]
    public async Task VerifyOnceSwitchWithoutReadingRelaunchAndRemove()
    {
        var storage = new Storage { Choice = 0, Secret = null };
        using var first = new ChannelHandler(_ => Personal(ReleaseList(Newer)));
        await using (var app = Open(first, storage))
        {
            await app.VerifyAndSaveAsync(Candidate);
            Assert.Equal(Candidate, Assert.Single(first.Credentials));
            Assert.Equal(Candidate, storage.Secret);
            Assert.Equal(1, storage.Writes);
            Assert.Equal(1, storage.Choice);
            Assert.Equal(new UpdateAccess(true, UpdateChannel.GitHubPersonal, true), app.State.Access);
            Assert.Equal(Newer, app.State.Release!.Version);
            Assert.DoesNotContain(Candidate, app.State.ToString(), StringComparison.Ordinal);
            app.SelectChannel(UpdateChannel.GitHubAnonymous);
            Assert.Equal(2, storage.Choice);
            Assert.Null(app.State.Release);
            await app.DownloadAsync();
            Assert.Single(first.Credentials);
        }
        using var second = new ChannelHandler(_ => ReleaseList(HostVersion));
        await using (var app = Open(second, storage))
        {
            await app.CheckAsync(atLaunch: true);
            Assert.Equal(new UpdateAccess(true, UpdateChannel.GitHubAnonymous), app.State.Access);
            Assert.Null(Assert.Single(second.Credentials));
            Assert.Empty(storage.Interactions);
            app.SelectChannel(UpdateChannel.GitHubPersonal);
            Assert.Equal(1, storage.Choice);
            Assert.Equal(UpdateStage.Idle, app.State.Stage);
        }
        using var third = new ChannelHandler(_ => Personal(ReleaseList(HostVersion)));
        await using (var app = Open(third, storage))
        {
            await app.CheckAsync(atLaunch: true);
            Assert.Equal(Candidate, Assert.Single(third.Credentials));
            Assert.False(Assert.Single(storage.Interactions));
            Assert.Equal(UpdateStage.Current, app.State.Stage);
            Assert.Null(app.State.Release);
            Assert.Equal(new UpdateQuota(4990, 5000), app.State.Quota);
            await app.RemoveTokenAsync();
            Assert.Null(storage.Secret);
            Assert.Equal(0, storage.Choice);
            Assert.Equal(new UpdateState(), app.State);
        }
    }

    [Fact]
    public async Task LockedAtLaunchTriesAnonymousOnceAndManualCheckCanAuthorize()
    {
        var storage = new Storage { Locked = true };
        using var handler = new ChannelHandler(n => n == 1 ? new(HttpStatusCode.TooManyRequests) :
            Personal(new(HttpStatusCode.OK) { Content = new StringContent("[]") }));
        await using var app = Open(handler, storage);
        await app.CheckAsync(atLaunch: true);
        Assert.Equal(UpdateStage.RateLimited, app.State.Stage);
        Assert.Equal(UpdateQueryFailure.Unreadable, app.State.Access.Fallback);
        Assert.Equal(UpdateChannel.GitHubAnonymous, app.State.Access.Effective);
        Assert.Equal(1, storage.Choice);
        Assert.Null(Assert.Single(handler.Credentials));
        await app.CheckAsync();
        Assert.Equal([false, true], storage.Interactions);
        Assert.Equal([null, Saved], handler.Credentials);
        Assert.Equal(UpdateStage.Current, app.State.Stage);
        Assert.Null(app.State.Release);
        Assert.Equal(new UpdateAccess(true, UpdateChannel.GitHubPersonal, true), app.State.Access);
        Assert.Equal(4990, app.State.Quota!.Remaining);
        Assert.Equal(0, storage.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedSecondPageDiscardsTheOfferAndRestartsAnonymouslyFromPageOne(bool rejected)
    {
        var storage = new Storage();
        using var handler = new ChannelHandler(n => n switch
        {
            1 => NextPage(Personal(ReleaseList(Newer))),
            2 => rejected ? new(HttpStatusCode.Unauthorized) : ReleaseList(Newer),
            _ => ReleaseList(HostVersion)
        });
        await using var app = Open(handler, storage);
        await app.CheckAsync();
        Assert.Equal([Saved, Saved, null], handler.Credentials);
        Assert.Equal(["?per_page=50&page=1", "?per_page=50&page=2", "?per_page=50&page=1"], handler.Pages);
        Assert.Equal(UpdateStage.Current, app.State.Stage);
        Assert.Null(app.State.Release);
        Assert.Null(app.State.Quota);
        Assert.Equal(new UpdateAccess(true, UpdateChannel.GitHubPersonal,
            Fallback: rejected ? UpdateQueryFailure.InvalidToken : UpdateQueryFailure.Unverified), app.State.Access);
        Assert.Equal(1, storage.Choice);
        Assert.Equal(0, storage.Writes);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, nameof(UpdateStage.Denied))]
    [InlineData(HttpStatusCode.TooManyRequests, nameof(UpdateStage.RateLimited))]
    [InlineData(HttpStatusCode.ServiceUnavailable, nameof(UpdateStage.NetworkError))]
    [InlineData(HttpStatusCode.OK, nameof(UpdateStage.InvalidRelease))]
    public async Task ServiceAndMetadataErrorsDoNotRetryAsAnonymous(HttpStatusCode code, string stage)
    {
        var storage = new Storage();
        using var handler = new ChannelHandler(_ => Personal(new(code) { Content = new StringContent("invalid") }));
        await using var app = Open(handler, storage);
        await app.CheckAsync();
        Assert.Equal(stage, app.State.Stage.ToString());
        Assert.Equal(Saved, Assert.Single(handler.Credentials));
        Assert.Null(app.State.Access.Fallback);
        Assert.Null(app.State.Quota);
        Assert.Equal(0, storage.Writes);
    }

    [Theory]
    [InlineData("malformed", nameof(UpdateQueryFailure.InvalidToken), 1)]
    [InlineData("refused", nameof(UpdateQueryFailure.InvalidToken), 2)]
    [InlineData("anonymous", nameof(UpdateQueryFailure.Unverified), 2)]
    [InlineData("rate", nameof(UpdateQueryFailure.RateLimited), 2)]
    [InlineData("network", nameof(UpdateQueryFailure.Unavailable), 2)]
    [InlineData("save", nameof(UpdateQueryFailure.SaveFailed), 2)]
    [InlineData("remove", nameof(UpdateQueryFailure.SaveFailed), 1)]
    public async Task FailedEditsKeepThePreviousTokenChannelAndOffer(string mode, string failure, int requests)
    {
        var storage = new Storage { Choice = 2, RejectWrites = true };
        using var handler = new ChannelHandler(n => n == 1 ? ReleaseList(Newer) : mode switch
        {
            "refused" => new(HttpStatusCode.Unauthorized),
            "anonymous" => ReleaseList(Newer),
            "rate" => new(HttpStatusCode.TooManyRequests),
            "network" => throw new HttpRequestException(Candidate),
            _ => Personal(ReleaseList(HostVersion))
        });
        await using var app = Open(handler, storage);
        await app.CheckAsync();
        var previous = app.State;
        if (mode == "remove") await app.RemoveTokenAsync();
        else await app.VerifyAndSaveAsync(mode == "malformed" ? "unrelated" : Candidate);
        Assert.Equal(failure, app.State.ChannelProblem!.Failure.ToString());
        Assert.Equal(previous, app.State with { ChannelProblem = null });
        Assert.Equal(2, storage.Choice);
        Assert.Equal(Saved, storage.Secret);
        Assert.Equal(mode is "save" or "remove" ? 1 : 0, storage.Writes);
        Assert.Equal(requests, handler.Credentials.Count);
        Assert.Empty(storage.Interactions);
        Assert.DoesNotContain(Candidate, app.State.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task QuitDuringVerificationDoesNotCommitTheInFlightCandidate()
    {
        var storage = new Storage();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(async (_, _) =>
        {
            sent.SetResult();
            await finish.Task.WaitAsync(WaitLimit, CancellationToken.None);
            return Personal(ReleaseList(Newer));
        });
        await using var app = Open(handler, storage);
        var verification = app.VerifyAndSaveAsync(Candidate);
        await sent.Task.WaitAsync(WaitLimit);
        Assert.Equal(UpdateStage.VerifyingToken, app.State.Stage);
        Assert.Same(verification, app.CheckAsync());
        Assert.Same(verification, app.RemoveTokenAsync());
        Assert.Same(verification, app.DownloadAsync());
        app.SelectChannel(UpdateChannel.GitHubAnonymous);
        var shutdown = app.DisposeAsync().AsTask();
        finish.SetResult();
        await shutdown.WaitAsync(WaitLimit);
        Assert.Equal(0, storage.Writes);
        Assert.Equal(Saved, storage.Secret);
        Assert.Equal(1, storage.Choice);
    }

    [Fact]
    public async Task VerifiedDownloadRemainsCredentialFreeAndCannotBeLostByEditingSettings()
    {
        var storage = new Storage();
        using var handler = new ChannelHandler(n => n == 1 ? Personal(ReleaseList(Newer)) : Download(Payload));
        await using var app = Open(handler, storage);
        await app.CheckAsync();
        await app.DownloadAsync();
        app.SelectChannel(UpdateChannel.GitHubAnonymous);
        await app.RemoveTokenAsync();
        await app.VerifyAndSaveAsync(Candidate);
        Assert.Equal([Saved, null], handler.Credentials);
        Assert.Equal(UpdateStage.Downloaded, app.State.Stage);
        Assert.True(app.State.Access.Verified);
        Assert.Equal(1, storage.Choice);
        Assert.Equal(0, storage.Writes);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target));
    }

    private MacUpdater Open(HttpMessageHandler handler, Storage storage) =>
        new(new MacGitHubUpdates(handler), () => _folder.FullName,
            preferences: new MacUpdatePreferences(storage, storage.Choice, choice => storage.Choice = choice));

    private static HttpResponseMessage NextPage(HttpResponseMessage response)
    {
        response.Headers.Add("Link",
            "<https://api.github.com/repos/XingHaiHuShen/StellaTide/releases?per_page=50&page=2>; rel=\"next\"");
        return response;
    }

    private static HttpResponseMessage Personal(HttpResponseMessage response)
    {
        response.Headers.Add("X-RateLimit-Limit", "5000");
        response.Headers.Add("X-RateLimit-Remaining", "4990");
        return response;
    }

    private sealed class ChannelHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal List<string?> Credentials { get; } = [];
        internal List<string> Pages { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Credentials.Add(request.Headers.Authorization?.Parameter);
            Pages.Add(request.RequestUri!.Query);
            return Task.FromResult(respond(Credentials.Count));
        }
    }

    private sealed class Storage : IMacUpdateKeychain
    {
        internal int Choice { get; set; } = 1;
        internal bool Locked { get; init; }
        internal bool RejectWrites { get; init; }
        internal int Writes { get; private set; }
        internal string? Secret { get; set; } = Saved;
        internal List<bool> Interactions { get; } = [];

        public string? Read(bool allowInteraction)
        {
            Interactions.Add(allowInteraction);
            return !Locked || allowInteraction ? Secret : null;
        }

        public bool TrySave(string token) => Change(token);
        public bool TryRemove() => Change(null);

        private bool Change(string? value)
        {
            Writes++;
            if (RejectWrites) return false;
            Secret = value;
            return true;
        }
    }
}
