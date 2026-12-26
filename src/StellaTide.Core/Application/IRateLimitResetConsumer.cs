using StellaTide.Domain;

namespace StellaTide.Application;

// The account fingerprint and deadline are local safeguards. They never become RPC parameters.
internal readonly record struct ResetContext(string? AccountKey, DateTimeOffset? AutomaticExpiry = null)
{
    internal static readonly TimeSpan LeadTime = TimeSpan.FromMinutes(1);
    internal DateTimeOffset? GrantedAt { get; init; }
    internal DateTimeOffset? ManualAt { get; init; }
    internal IReadOnlyList<RateLimitResetCredit>? ManualCredits { get; init; }
    internal Action? BeforeSend { get; init; }
    internal IResetSession? Session { get; init; }
    internal object? AccountGeneration { get; init; }
    internal RateLimitResetCredit? SelectedCredit { get; init; }
    internal bool RetryPending { get; init; }

    // All active windows intersect at this instant. The latest endpoint
    // protects their final overlap even if the next response omits a card.
    internal DateTimeOffset? ManualWindowAt(DateTimeOffset at) =>
        ManualCredits?.Where(credit => InWindow(credit, at)).Max(credit => credit.ExpiresAt);

    internal static bool InWindow(RateLimitResetCredit credit, DateTimeOffset at) =>
        credit.IsCodexRateLimitReset && credit.Status == "available" && credit.GrantedAt <= at &&
        credit.ExpiresAt is { } expiry && expiry > at && expiry - at <= LeadTime;

    internal static bool Overlaps(DateTimeOffset previous, DateTimeOffset next, DateTimeOffset? grantedAt) =>
        previous == next || ((grantedAt is null || grantedAt < previous) && (previous - next).Duration() < LeadTime);
}

// A retry carries the original card ID. A completed window has no retry target.
internal readonly record struct ResetWindow(string Account, DateTimeOffset? Expiry,
    string? RetryCreditId = null, DateTimeOffset? ManualAt = null, int AutomaticAttempts = 0,
    DateTimeOffset? RetryAt = null);

internal sealed class ResetAccountChangedException : Exception;

public interface IRateLimitResetConsumer
{
    internal IReadOnlyList<ResetWindow> RestoreWindows() => [];
    internal bool CanSchedule(string account, string creditId, DateTimeOffset expiry) => true;

    Task<RateLimitResetOutcome> ConsumeAsync(
        string? creditId,
        CancellationToken cancellationToken = default);

    internal Task<RateLimitResetOutcome> ConsumeAsync(
        string? creditId, ResetContext context, CancellationToken cancellationToken) =>
        ConsumeAsync(creditId, cancellationToken);
}
