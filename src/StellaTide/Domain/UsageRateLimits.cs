namespace StellaTide.Domain;

public sealed record UsageRateLimits(
    IReadOnlyList<UsageLimitBucket> Limits,
    string? PlanType,
    ResetCreditSummary? ResetCredits);
