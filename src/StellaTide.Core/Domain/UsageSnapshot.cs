namespace StellaTide.Domain;

public sealed record UsageSnapshot(
    UsageRateLimits RateLimits,
    DateTimeOffset FetchedAt)
{
    internal CreditDetails? ReadOnlyDetails { get; init; }

    // Both Codex adapters separate actionable credits from display values.
    internal UsageRateLimits? ResetSource { get; init; }
    internal UsageRateLimits ResetLimits => ResetSource ?? RateLimits;

    // Windows also offers the unlisted remainder of a partial response. Every
    // supplied row must verify before the server may choose an unspecified card.
    internal bool CanUseNextReset => ResetSource is null ||
        ResetSource.ResetCredits is { Credits: null } ||
        ResetSource.ResetCredits is { Credits.Count: > 0 } verified &&
        verified.Credits.Count < verified.AvailableCount &&
        RateLimits.ResetCredits?.Credits?.Count == verified.Credits.Count;

    public IReadOnlyList<UsageLimitBucket> GeneralLimits => RateLimits.Limits
        .Where(limit => limit.IsGeneral)
        .ToArray();

    public IReadOnlyList<UsageWindow> GeneralWindows => GeneralLimits
        .SelectMany(limit => limit.Windows)
        .OrderBy(window => window.WindowDurationMinutes ?? long.MaxValue)
        .ToArray();

    public UsageWindow? MostConstrainedWindow => MostConstrained(GeneralWindows);

    internal static UsageWindow? MostConstrained(IReadOnlyList<UsageWindow> windows) => windows
        .OrderBy(window => window.RemainingPercent)
        .ThenBy(window => window.ResetsAt ?? DateTimeOffset.MaxValue)
        .FirstOrDefault();
}
