namespace StellaTide.Domain;

public sealed record UsageRateLimits(
    IReadOnlyList<UsageLimitBucket> Limits,
    string? PlanType,
    ResetCreditSummary? ResetCredits)
{
    // A local fingerprint for account-specific opt-in. No raw account ID leaves the adapter.
    internal string? AccountKey { get; init; }

    // The other windows can still be displayed. An incomplete reply is
    // never sufficient evidence for an irreversible reset.
    internal bool HasMalformedWindows { get; init; }
}
