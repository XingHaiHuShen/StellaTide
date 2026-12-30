using System.Globalization;
using StellaTide.Localization;

namespace StellaTide.Application;

// Keep the reason, not a pretranslated sentence, while showing a cached reading.
internal sealed record UsageRefreshError(string ResourceKey, string? Detail = null)
{
    public string Format() => Detail is null ? Strings.Get(ResourceKey) : Strings.Format(ResourceKey, Detail);
}

public static class UsageTextFormatter
{
    private static readonly TimeSpan DayLabelThreshold = TimeSpan.FromDays(1);

    internal static string? CodexPlanName(string? planType) => planType?.Trim().ToLowerInvariant() switch
    {
        "free" => "Free",
        "go" => "Go",
        "plus" => "Plus",
        "pro" or "prolite" => "Pro",
        "team" or "business" or "self_serve_business_usage_based" => "Business",
        "enterprise" or "enterprise_cbp_usage_based" or "ent26" => "Enterprise",
        "edu" => "Edu",
        _ => null
    };

    internal static UsageRefreshError DescribeError(string message)
    {
        if (message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("cannot find", StringComparison.OrdinalIgnoreCase))
        {
            return new("Error_CliNotFound");
        }

        if (message.Contains("login", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
        {
            return new("Error_LoginRequired");
        }

        if (IsRateLimitConnectionError(message))
        {
            return new("Error_RateLimitConnection");
        }

        var detail = message.Length > 100 ? message[..100] + "…" : message;
        return new("Error_Unexpected", detail);
    }

    internal static bool IsRateLimitConnectionError(string message) =>
        message.Contains("failed to fetch codex rate limits", StringComparison.OrdinalIgnoreCase) &&
        message.Contains("error sending request", StringComparison.OrdinalIgnoreCase);

    // For a fixed reset and format, the precise label shows the day or whole
    // minutes. Expiry also changes the row's state, even in the final minute.
    internal static bool CanReusePreciseCountdown(TimeSpan displayed, TimeSpan remaining)
    {
        if (displayed <= TimeSpan.Zero || remaining <= TimeSpan.Zero) return false;
        if (displayed >= DayLabelThreshold && remaining >= DayLabelThreshold) return true;
        return displayed.Ticks / TimeSpan.TicksPerMinute == remaining.Ticks / TimeSpan.TicksPerMinute;
    }

    public static string FormatReset(
        DateTimeOffset reset,
        DateTimeOffset? now = null,
        TimeFormatPreference timeFormatPreference = TimeFormatPreference.Automatic,
        bool preciseCountdown = false)
    {
        var remaining = reset - (now ?? DateTimeOffset.Now);
        if (remaining <= TimeSpan.Zero)
        {
            return Strings.Get(preciseCountdown ? "Usage_ResetAwaitingUpdate" : "Usage_ResetsNow");
        }

        if (remaining < DayLabelThreshold)
        {
            var resetTime = TimeTextFormatter.FormatTime(reset, timeFormatPreference);
            if (!preciseCountdown)
            {
                return Strings.Format("Usage_ResetsInHours", (int)Math.Ceiling(remaining.TotalHours), resetTime);
            }

            if (remaining < TimeSpan.FromMinutes(1))
            {
                return Strings.Format("Usage_ResetsInLessThanMinute", resetTime);
            }

            if (remaining.Hours == 0)
            {
                return Strings.Format("Usage_ResetsInMinutes", remaining.Minutes, resetTime);
            }

            return remaining.Minutes == 0
                ? Strings.Format("Usage_ResetsInHours", remaining.Hours, resetTime)
                : Strings.Format("Usage_ResetsInHoursAndMinutes", remaining.Hours, remaining.Minutes, resetTime);
        }

        return Strings.Format(
            "Usage_ResetsAt",
            TimeTextFormatter.FormatDayAndTime(reset, timeFormatPreference));
    }

    public static string ColorForRemaining(double remainingPercent) => remainingPercent switch
    {
        <= 10 => "#E16D76",
        <= 25 => "#DDA56D",
        _ => "#E7E7E7"
    };
}
