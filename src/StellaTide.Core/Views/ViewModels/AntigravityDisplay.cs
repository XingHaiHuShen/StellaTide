using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;

namespace StellaTide.Views.ViewModels;

internal static class AntigravityDisplay
{
    internal static bool ExpandThirdParty(AntigravityQuota? quota) =>
        quota is { Gemini.Count: 0, ThirdParty.Count: > 0 };

    internal static AntigravityBucket? Selected(AntigravityReading reading, SourcePreferences preferences)
    {
        if (!preferences.AntigravityEnabled || reading.Error != null || reading.Quota == null) return null;
        var buckets = reading.Quota.GetBuckets(preferences.Group);
        if (preferences.Window == DisplayedLimitPreference.MostConstrained)
            return buckets.Where(b => b.Available && b.RemainingFraction.HasValue)
                .OrderBy(b => b.RemainingFraction).ThenBy(b => b.Period).FirstOrDefault();

        var weekly = buckets.FirstOrDefault(b => b.Period == AntigravityPeriod.Weekly);
        // An invalid or disabled 5h row is still present. Only a weekly-only
        // group can temporarily stand in for a missing five-hour window.
        var selected = preferences.Window == DisplayedLimitPreference.Weekly
            ? weekly : buckets.FirstOrDefault(b => b.Period == AntigravityPeriod.FiveHours) ?? weekly;
        return selected is { Available: true } ? selected : null;
    }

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
