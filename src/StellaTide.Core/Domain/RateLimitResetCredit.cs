namespace StellaTide.Domain;

public sealed record RateLimitResetCredit(
    string Id,
    string Status,
    DateTimeOffset GrantedAt,
    DateTimeOffset? ExpiresAt,
    string? Title,
    string? Description)
{
    internal bool IsCodexRateLimitReset { get; init; }
    // Only an explicit null establishes that this credit never expires.
    internal bool HasNoExpiry { get; init; }
}
