namespace StellaTide.Application;

public enum RateLimitResetUseStatus
{
    Reset,
    AlreadyRedeemed,
    NothingToReset,
    NoCredit,
    TimedOut,
    Failed,
    AccountUnverified
}

public sealed record RateLimitResetUseResult(
    RateLimitResetUseStatus Status,
    string? ErrorMessage = null);
