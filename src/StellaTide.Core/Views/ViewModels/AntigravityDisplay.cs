using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;

namespace StellaTide.Views.ViewModels;

// The picker always identifies the saved preference. A temporary display
// must leave the available alternative selectable, even if it is the only one.
internal readonly record struct AntigravityPeriods(
    DisplayedLimitPreference Saved, AntigravityBucket? FiveHours, AntigravityBucket? Weekly)
{
    internal bool Allows(DisplayedLimitPreference option) => option switch
    {
        DisplayedLimitPreference.FiveHour => FiveHours?.Available == true,
        DisplayedLimitPreference.Weekly => Weekly?.Available == true,
        DisplayedLimitPreference.MostConstrained => FivePercent != null && WeekPercent != null,
        _ => false
    };

    internal bool Includes(DisplayedLimitPreference option) => Saved == option || Allows(option);
    internal bool ShowPicker => (FiveHours?.Available == true && Saved != DisplayedLimitPreference.FiveHour) ||
        (Weekly?.Available == true && Saved != DisplayedLimitPreference.Weekly);
    internal bool IsFallback => !Allows(Saved) && Selected != null;

    private double? FivePercent => FiveHours is { Available: true } ? FiveHours.RemainingFraction : null;
    private double? WeekPercent => Weekly is { Available: true } ? Weekly.RemainingFraction : null;

    internal AntigravityBucket? Selected
    {
        get
        {
            if (Saved == DisplayedLimitPreference.MostConstrained)
            {
                if (FivePercent is not { } five) return WeekPercent != null ? Weekly : null;
                return WeekPercent < five ? Weekly : FiveHours;
            }
            // An invalid or disabled row is present. Only a genuinely absent
            // 5-hour window can borrow the same group's weekly quota.
            var selected = Saved == DisplayedLimitPreference.Weekly ? Weekly : FiveHours ?? Weekly;
            return selected is { Available: true } ? selected : null;
        }
    }
}

internal static class AntigravityDisplay
{
    // Prefer a usable reading. With none, keep the first group's explanation visible.
    internal static bool ExpandThirdParty(AntigravityQuota? quota) =>
        quota is { ThirdParty.Count: > 0 } && (quota.Gemini.Count == 0 ||
            !quota.Gemini.Any(bucket => bucket.Available) && quota.ThirdParty.Any(bucket => bucket.Available));

    internal static AntigravityPeriods Periods(AntigravityReading reading, SourcePreferences preferences)
    {
        var buckets = preferences.AntigravityEnabled && reading.Error == null
            ? reading.Quota?.GetBuckets(preferences.Group) : null;
        return new(preferences.Window,
            buckets?.FirstOrDefault(b => b.Period == AntigravityPeriod.FiveHours),
            buckets?.FirstOrDefault(b => b.Period == AntigravityPeriod.Weekly));
    }

    internal static AntigravityBucket? Selected(AntigravityReading reading, SourcePreferences preferences) =>
        Periods(reading, preferences).Selected;

    internal static string Value(AntigravityBucket? bucket) => bucket switch
    {
        { Available: true, RemainingFraction: { } fraction } => $"{Math.Round(fraction * 100):0}%",
        { Available: true, RemainingAmount: { } amount } => Strings.Format("Antigravity_Count", amount),
        _ => "—"
    };

    internal static string Reset(AntigravityBucket bucket, DateTimeOffset now, TimeFormatPreference timeFormat) =>
        bucket.Available && bucket.ResetsAt is { } reset
            ? UsageTextFormatter.FormatReset(reset.ToLocalTime(), now, timeFormat, preciseCountdown: true)
            : Strings.Get("Usage_ResetUnavailable");

    internal static WeeklyUsage? Weekly(AntigravityBucket bucket, DateTimeOffset now) =>
        bucket is { Available: true, Period: AntigravityPeriod.Weekly, RemainingFraction: { } fraction,
            ResetsAt: { } reset } && reset > now && reset - now <= TimeSpan.FromDays(7)
            ? WeeklyUsage.From(new UsageWindow("", 100d - fraction * 100d, 10_080, reset), now)
            : null;

    internal static string GroupName(AntigravityGroup group) =>
        group == AntigravityGroup.Gemini ? "Gemini" : Strings.Get("Sources_ThirdParty");

    internal static string PeriodName(AntigravityPeriod period) =>
        Strings.Get(period == AntigravityPeriod.Weekly ? "Usage_WeeklyLimit" : "Usage_FiveHourLimit");

    internal static string Problem(AntigravityError error) => Strings.Get(error switch
    {
        AntigravityError.NotFound => "Antigravity_NotFound",
        AntigravityError.Untrusted => "Antigravity_Untrusted",
        AntigravityError.SignedOut => "Antigravity_SignedOut",
        AntigravityError.Unavailable => "Antigravity_Unavailable",
        AntigravityError.Timeout => "Antigravity_Timeout",
        AntigravityError.RateLimited => "Antigravity_RateLimited",
        AntigravityError.Unsupported => "Antigravity_Unsupported",
        _ => "Antigravity_Failed"
    });

    internal static string Sync(AntigravityReading reading, TimeFormatPreference timeFormat) => reading switch
    {
        { Refreshing: true } => Strings.Get("Status_Syncing"),
        { Error: { } error } => Problem(error),
        { FetchedAt: { } at } => Strings.Format("Status_Updated",
            TimeTextFormatter.FormatTimeWithSeconds(at.ToLocalTime(), timeFormat)),
        _ => Strings.Get("Status_Waiting")
    };
}
