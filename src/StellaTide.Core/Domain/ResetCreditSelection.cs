using System.Text;

namespace StellaTide.Domain;

internal static class ResetCreditSelection
{
    private static bool IsCurrent(UsageWindow window, DateTimeOffset now) =>
        !window.WasClamped && !window.HasMalformedResetTime &&
        window.UsedPercent is >= 0 and <= 100 && window.WindowDurationMinutes is null or > 0 &&
        (window.ResetsAt is null || window.ResetsAt > now);

    // A count can stand in for card details, never for the general quota.
    // Only automatic redemption also requires evidence of consumption.
    internal static bool HasGeneralWindow(UsageRateLimits limits, DateTimeOffset now, bool requireUsage = false) =>
        !limits.HasMalformedWindows && limits.Limits.Any(bucket => bucket.IsGeneral &&
            bucket.Windows.Any(window => IsCurrent(window, now) && (!requireUsage || window.UsedPercent > 0)));

    internal static ResetAvailability? ForDisplay(ResetCreditSummary? summary, DateTimeOffset now)
    {
        if (summary is not { CountWasClamped: false, AvailableCount: >= 0 }) return null;
        var cards = VerifiedCards(summary, now, forUse: false);
        return new(summary.AvailableCount, cards.Select(card => card.ExpiresAt).OfType<DateTimeOffset>().ToArray(),
            cards.Count(card => card.HasNoExpiry));
    }

    internal static UsageRateLimits For(UsageRateLimits limits, IReadOnlyList<UsageLimitBucket> general,
        DateTimeOffset fetchedAt)
    {
        var account = string.IsNullOrWhiteSpace(limits.AccountKey) ? null : limits.AccountKey;
        if (limits.HasMalformedWindows) return new([], null, null) { AccountKey = account };
        var windows = general.Where(bucket => bucket.IsGeneral)
            .Select(bucket => new UsageLimitBucket("codex", "Codex", true,
                bucket.Windows.Where(window => IsCurrent(window, fetchedAt)).ToArray(),
                null, null, null, null))
            .ToArray();
        ResetCreditSummary? resets = null;
        if (limits.ResetCredits is { CountWasClamped: false, AvailableCount: >= 0 } summary)
        {
            // null permits asking the server to choose. An empty list forbids
            // falling back to that operation when a specific card is unsafe.
            IReadOnlyList<RateLimitResetCredit>? cards = [];
            if (account is not null && summary.AvailableCount > 0 && !summary.HasMalformedDetails &&
                windows.Any(bucket => bucket.Windows.Count > 0))
                cards = summary.Credits is { Count: > 0 } ? VerifiedCards(summary, fetchedAt, forUse: true) : null;
            resets = new(summary.AvailableCount, cards);
        }
        return new UsageRateLimits(windows, null, resets) { AccountKey = account };
    }

    // Both projections resolve conflicting records and order dates identically.
    // A trustworthy date alone does not establish the credit's type or identity.
    private static RateLimitResetCredit[] VerifiedCards(ResetCreditSummary summary,
        DateTimeOffset now, bool forUse)
    {
        // A rejected record could contradict a parsed card with the same ID.
        if (summary.AvailableCount == 0 || summary.HasMalformedDetails ||
            summary.Credits is not { Count: > 0 } cards) return [];

        bool IsLive(RateLimitResetCredit card) =>
            string.Equals(card.Status, "available", StringComparison.OrdinalIgnoreCase) &&
            card.GrantedAt <= now && (card.ExpiresAt is null || card.ExpiresAt > now);

        var verified = new List<RateLimitResetCredit>();
        var available = 0;
        foreach (var group in cards.Where(card => !string.IsNullOrWhiteSpace(card.Id))
                     .GroupBy(card => card.Id, StringComparer.Ordinal))
        {
            if (!group.Any(IsLive)) continue;
            // Include unknown or conflicting live IDs in this check. Choosing
            // a subset of too many IDs would be a guess.
            if (++available > summary.AvailableCount) return [];
            var first = group.First();
            if (first.HasNoExpiry != (first.ExpiresAt is null) ||
                !group.All(card => IsLive(card) && card.GrantedAt == first.GrantedAt &&
                    card.ExpiresAt == first.ExpiresAt && card.HasNoExpiry == first.HasNoExpiry)) continue;
            if (forUse && (!ValidId(first.Id) ||
                !group.All(card => card.IsCodexRateLimitReset && card.Status == "available"))) continue;
            verified.Add(first with { Title = null, Description = null });
        }

        return verified.OrderBy(card => card.ExpiresAt is null).ThenBy(card => card.ExpiresAt)
            .ThenBy(card => card.Id, StringComparer.Ordinal).ToArray();
    }

    private static bool ValidId(string id)
    {
        // IDs are opaque. Reject invalid input instead of trimming or rewriting it.
        if (id.Length is 0 or > 256 || char.IsWhiteSpace(id[0]) || char.IsWhiteSpace(id[^1])) return false;
        foreach (var rune in id.EnumerateRunes())
        {
            // Hangul fillers and the blank Braille cell are classified as letters or symbols.
            if (rune == Rune.ReplacementChar || rune.Value is 0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x2800 ||
                !(rune.Value == ' ' || Rune.IsLetter(rune) ||
                Rune.IsNumber(rune) || Rune.IsPunctuation(rune) || Rune.IsSymbol(rune))) return false;
        }
        return true;
    }
}
