namespace StellaTide.Domain;

public sealed record UsageLimitBucket(
    string LimitId,
    string Label,
    bool IsGeneral,
    IReadOnlyList<UsageWindow> Windows,
    CreditBalance? Credits,
    SpendLimit? IndividualLimit,
    string? ReachedState,
    bool? SpendControlReached)
{
    // A label derived from the bucket ID is not an explicit display name.
    internal bool UsesFallbackLabel { get; init; }
}
