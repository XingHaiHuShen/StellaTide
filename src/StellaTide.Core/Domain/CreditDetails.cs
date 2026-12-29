using System.Globalization;
using System.Text;

namespace StellaTide.Domain;

internal sealed record CreditDetails(
    CreditBalance? Balance,
    SpendLimit? Spending,
    ResetAvailability? Resets,
    IReadOnlyList<ModelLimit> Models)
{
    internal static CreditDetails? From(UsageRateLimits limits, DateTimeOffset now)
    {
        var general = limits.Limits.FirstOrDefault(bucket => bucket.IsGeneral);
        var balance = general?.Credits;
        if (balance is not null)
            balance = balance with { Balance = balance.Unlimited ? null : DisplayText(balance.Balance) };

        SpendLimit? spending = null;
        if (general?.IndividualLimit is { WasClamped: false, RemainingPercent: >= 0 and <= 100 } spend &&
            DisplayText(spend.Used) is { } used && DisplayText(spend.Limit) is { } maximum)
            spending = spend with { Used = used, Limit = maximum };

        var resets = limits.HasMalformedWindows ? null : ResetCreditSelection.ForDisplay(limits.ResetCredits, now);
        var models = new List<ModelLimit>();
        foreach (var bucket in limits.Limits.Where(bucket => !bucket.IsGeneral))
        {
            var label = DisplayText(bucket.Label);
            var name = bucket.UsesFallbackLabel || label == bucket.LimitId ? string.Empty : label ?? string.Empty;
            foreach (var window in bucket.Windows)
            {
                if (!window.WasClamped && window.UsedPercent is >= 0 and <= 100 && window.WindowDurationMinutes is null or > 0 &&
                    DisplayText(window.Label) is { } period)
                    models.Add(new(name, window with { Label = period }));
            }
        }

        return balance is null && spending is null && resets is null && models.Count == 0
            ? null : new(balance, spending, resets, models.ToArray());
    }

    // Discard overlong values in full. Shortening an amount could change its meaning.
    private static string? DisplayText(string? value)
    {
        if (value is null || value.Length > 96 || string.IsNullOrWhiteSpace(value)) return null;
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control
                or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return null;
        }
        return value.Trim();
    }
}

internal sealed record ResetAvailability(long Count, IReadOnlyList<DateTimeOffset> Expirations, int NonExpiring = 0)
{
    internal long UnknownExpiry => Count - Expirations.Count - NonExpiring;
}

internal sealed record ModelLimit(string Name, UsageWindow Window);
