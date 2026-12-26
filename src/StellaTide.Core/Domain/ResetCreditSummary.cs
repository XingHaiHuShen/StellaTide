namespace StellaTide.Domain;

public sealed record ResetCreditSummary(
    long AvailableCount,
    IReadOnlyList<RateLimitResetCredit>? Credits)
{
    internal bool CountWasClamped { get; init; }
    internal bool HasMalformedDetails { get; init; }
}
