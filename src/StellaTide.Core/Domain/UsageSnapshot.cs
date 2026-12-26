namespace StellaTide.Domain;

public sealed record UsageSnapshot(
    UsageRateLimits RateLimits,
    DateTimeOffset FetchedAt)
{
    internal CreditDetails? ReadOnlyDetails { get; init; }

    // A host can keep actionable cards out of its public, display-only limits.
    // Windows continues to use the original response.
    internal UsageRateLimits? ResetSource { get; init; }
    internal UsageRateLimits ResetLimits => ResetSource ?? RateLimits;

    public IReadOnlyList<UsageLimitBucket> GeneralLimits => RateLimits.Limits
        .Where(limit => limit.IsGeneral)
        .ToArray();

    public IReadOnlyList<UsageWindow> GeneralWindows => GeneralLimits
        .SelectMany(limit => limit.Windows)
        .OrderBy(window => window.WindowDurationMinutes ?? long.MaxValue)
        .ToArray();

    public UsageWindow? MostConstrainedWindow => GeneralWindows
        .OrderBy(window => window.RemainingPercent)
        .ThenBy(window => window.ResetsAt ?? DateTimeOffset.MaxValue)
        .FirstOrDefault();
}
