using StellaTide.Domain;

namespace StellaTide.Application;

internal enum AntigravityError
{
    NotFound, Untrusted, SignedOut, Unavailable, Timeout, RateLimited, Unsupported, Failed
}

internal sealed class AntigravityException(AntigravityError error) : Exception(error.ToString())
{
    internal AntigravityError Error { get; } = error;
}

internal sealed record AntigravityReading(
    AntigravityQuota? Quota = null,
    DateTimeOffset? FetchedAt = null,
    AntigravityError? Error = null,
    bool Refreshing = false);
