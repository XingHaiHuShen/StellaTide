using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using StellaTide.Application.Updates;

namespace StellaTide.Infrastructure.Updates;

internal static class GitHubReleaseAccess
{
    private const int AnonymousLimit = 60;

    // Only attach this header to a host's fixed release metadata request.
    // The same client also downloads public packages without credentials.
    internal static AuthenticationHeaderValue PersonalAuthorization(string token)
    {
        static bool HasPrefixAndValue(string value, string prefix) =>
            value.Length > prefix.Length && value.StartsWith(prefix, StringComparison.Ordinal);

        // Avoid sending an unrelated credential if someone pastes the wrong value.
        if (token is null || token.Length > 4096 ||
            (!HasPrefixAndValue(token, "github_pat_") && !HasPrefixAndValue(token, "ghp_")) ||
            token.Any(c => c != '_' && !char.IsAsciiLetterOrDigit(c)))
        {
            throw new UpdateQueryException(UpdateQueryFailure.InvalidToken);
        }
        return new AuthenticationHeaderValue("Bearer", token);
    }

    internal static UpdateQuota? ValidateResponse(HttpResponseMessage response, bool personal, int maximumBytes)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new UpdateQueryException(personal ? UpdateQueryFailure.InvalidToken : UpdateQueryFailure.Denied);
        }
        var remaining = HeaderNumber(response.Headers, "X-RateLimit-Remaining");
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            throw AccessFailure(response, remaining == 0);
        }
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > maximumBytes)
        {
            throw new InvalidDataException("Invalid GitHub release response.");
        }

        // A proxy can strip Authorization and still get a public release with HTTP 200.
        var limit = HeaderNumber(response.Headers, "X-RateLimit-Limit");
        if (personal && limit is not (> AnonymousLimit and <= int.MaxValue))
        {
            throw new UpdateQueryException(UpdateQueryFailure.Unverified);
        }

        return limit is > 0 and <= int.MaxValue && remaining is >= 0 && remaining <= limit
            ? new UpdateQuota((int)remaining.Value, (int)limit.Value) : null;
    }

    private static long? HeaderNumber(HttpResponseHeaders headers, string name) =>
        headers.NonValidated.TryGetValues(name, out var values) && values.Count == 1 &&
        long.TryParse(values.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static UpdateQueryException AccessFailure(HttpResponseMessage response, bool exhausted)
    {
        var retry = response.Headers.RetryAfter;
        if (!exhausted && retry is null && response.StatusCode == HttpStatusCode.Forbidden)
        {
            return new UpdateQueryException(UpdateQueryFailure.Denied);
        }

        var now = DateTimeOffset.UtcNow;
        var retryAt = retry?.Delta is { } delay ? now + delay : retry?.Date;
        // GitHub also sends the hourly reset on secondary limits, where only Retry-After applies.
        if (exhausted && HeaderNumber(response.Headers, "X-RateLimit-Reset") is { } seconds &&
            seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            var reset = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (retryAt is null || reset > retryAt) retryAt = reset;
        }
        return new UpdateQueryException(UpdateQueryFailure.RateLimited, retryAt > now ? retryAt : null);
    }
}
