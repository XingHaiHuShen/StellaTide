namespace StellaTide.Application;

// The account fingerprint and deadline are local safeguards. They never become RPC parameters.
internal readonly record struct ResetContext(string? AccountKey, DateTimeOffset? AutomaticExpiry = null);

public interface IRateLimitResetConsumer
{
    Task<RateLimitResetOutcome> ConsumeAsync(
        string? creditId,
        CancellationToken cancellationToken = default);

    internal Task<RateLimitResetOutcome> ConsumeAsync(
        string? creditId, ResetContext context, CancellationToken cancellationToken) =>
        ConsumeAsync(creditId, cancellationToken);
}
