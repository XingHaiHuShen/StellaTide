using System.Globalization;
using CodexUsageWidget.Localization;

namespace CodexUsageWidget.Application;

public static class UsageTextFormatter
{
    public static string ToFriendlyError(string message)
    {
        if (message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("cannot find", StringComparison.OrdinalIgnoreCase))
        {
            return Strings.Get("Error_CliNotFound");
        }

        if (message.Contains("login", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
        {
            return Strings.Get("Error_LoginRequired");
        }

        if (IsRateLimitConnectionError(message))
        {
            return Strings.Get("Error_RateLimitConnection");
        }

        var detail = message.Length > 100 ? message[..100] + "…" : message;
        return Strings.Format("Error_Unexpected", detail);
    }

    internal static bool IsRateLimitConnectionError(string message) =>
        message.Contains("failed to fetch codex rate limits", StringComparison.OrdinalIgnoreCase) &&
        message.Contains("error sending request", StringComparison.OrdinalIgnoreCase);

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

        if (remaining < TimeSpan.FromHours(24))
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
