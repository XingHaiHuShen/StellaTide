using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Updates;

namespace StellaTide.Core.Tests;

public sealed class GitHubReleaseAccessTests
{
    [Theory]
    [InlineData("ghp_example")]
    [InlineData("github_pat_example")]
    public void OnlyPersonalTokensProduceABearerHeader(string token)
    {
        var header = GitHubReleaseAccess.PersonalAuthorization(token);
        Assert.Equal("Bearer", header.Scheme);
        Assert.Equal(token, header.Parameter);
        var error = Assert.Throws<UpdateQueryException>(() => GitHubReleaseAccess.PersonalAuthorization(token + " "));
        Assert.Equal(UpdateQueryFailure.InvalidToken, error.Failure);
    }

    [Fact]
    public void PersonalAccessRequiresASingleLimitAboveTheAnonymousCeiling()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.Add("X-RateLimit-Remaining", "60");
        response.Headers.Add("X-RateLimit-Limit", "60");
        UpdateQuota? Read(bool personal) => GitHubReleaseAccess.ValidateResponse(response, personal, 1024);
        Assert.Equal(new UpdateQuota(60, 60), Read(false));
        Assert.Equal(UpdateQueryFailure.Unverified, Assert.Throws<UpdateQueryException>(() => Read(true)).Failure);
        response.Headers.Remove("X-RateLimit-Limit");
        response.Headers.Add("X-RateLimit-Limit", "61");
        Assert.Equal(new UpdateQuota(60, 61), Read(true));
        response.Headers.Add("X-RateLimit-Remaining", "60");
        Assert.Null(Read(true));
        response.Headers.Add("X-RateLimit-Limit", "61");
        Assert.Equal(UpdateQueryFailure.Unverified, Assert.Throws<UpdateQueryException>(() => Read(true)).Failure);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true, nameof(UpdateQueryFailure.InvalidToken))]
    [InlineData(HttpStatusCode.Unauthorized, false, nameof(UpdateQueryFailure.Denied))]
    [InlineData(HttpStatusCode.Forbidden, true, nameof(UpdateQueryFailure.Denied))]
    [InlineData(HttpStatusCode.TooManyRequests, false, nameof(UpdateQueryFailure.RateLimited))]
    public void DistinguishesRejectedCredentialsFromAccessFailures(HttpStatusCode status, bool personal, string failure)
    {
        using var response = new HttpResponseMessage(status);
        var error = Assert.Throws<UpdateQueryException>(() => GitHubReleaseAccess.ValidateResponse(response, personal, 1024));
        Assert.Equal(failure, error.Failure.ToString());
        Assert.Null(error.RetryAt);
    }

    [Theory]
    [InlineData("0", 5, 10, 10)]
    [InlineData("0", 10, 5, 10)]
    [InlineData("0", null, 10, 10)]
    [InlineData("1", 5, 10, 5)]
    public void OnlyExhaustedQuotaUsesTheHourlyReset(string remaining, int? retry, int reset, int expected)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        response.Headers.Add("X-RateLimit-Remaining", remaining);
        response.Headers.Add("X-RateLimit-Reset", now.AddMinutes(reset).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        if (retry is { } delay) response.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddMinutes(delay));
        var error = Assert.Throws<UpdateQueryException>(() => GitHubReleaseAccess.ValidateResponse(response, true, 1024));
        Assert.Equal(UpdateQueryFailure.RateLimited, error.Failure);
        Assert.Equal(now.AddMinutes(expected), error.RetryAt);
    }
}
