namespace StellaTide.Application.Updates;

internal enum UpdateQueryFailure
{
    InvalidToken,
    Unverified,
    RateLimited,
    Denied,
    Unreadable,
    SaveFailed,
    Unavailable,
    Busy,
    Cancelled
}

internal sealed record UpdateProblem(UpdateQueryFailure Failure, DateTimeOffset? RetryAt = null);

internal sealed class UpdateQueryException(UpdateQueryFailure failure, DateTimeOffset? retryAt = null)
    : Exception("The update query failed.")
{
    internal UpdateQueryFailure Failure { get; } = failure;
    internal DateTimeOffset? RetryAt { get; } = retryAt;
}
