using System.Globalization;
using StellaTide.Domain;
using StellaTide.Localization;

namespace StellaTide.Views.ViewModels;

internal static class TokenActivityPresentation
{
    // Keep the exact peak so hosts can round percentages after scaling the integer counts.
    internal static (DateOnly Date, DailyTokenUsage? Usage, double Fraction)[] Calendar(
        IReadOnlyList<DailyTokenUsage> daily, DateOnly end, out long maximum)
    {
        var count = Math.Min(TokenActivitySummary.HistoryDays, end.DayNumber + 1);
        var first = end.DayNumber - count + 1;
        var days = new (DateOnly Date, DailyTokenUsage? Usage, double Fraction)[count];
        foreach (var usage in daily)
        {
            var index = usage.Date.DayNumber - first;
            if (index >= 0 && index < count)
            {
                days[index].Usage = usage;
            }
        }

        maximum = Math.Max(1L, days.Max(day => day.Usage?.Tokens ?? 0));
        for (var i = 0; i < count; i++)
        {
            var usage = days[i].Usage;
            days[i] = (DateOnly.FromDayNumber(first + i), usage,
                usage is { Tokens: > 0 } ? (double)usage.Tokens / maximum : 0d);
        }
        return days;
    }

    internal static (string Label, string? Value)[] Metrics(TokenActivitySummary? activity) =>
        activity?.WindowMetrics is { } window ?
    [
        (Strings.Get("Token_WindowTotal"), Number(window.Total) ?? "—"),
        (Strings.Get("Token_WindowPeak"), Number(window.Peak) ?? "—"),
        (Strings.Get("Token_WindowActive"), Days(window.ActiveDays) ?? "—")
    ] :
    [
        (Strings.Get("Token_Lifetime"), Number(activity?.LifetimeTokens)),
        (Strings.Get("Token_PeakDaily"), Number(activity?.PeakDailyTokens)),
        (Strings.Get("Token_LongestTurn"), Duration(activity?.LongestRunningTurnSeconds)),
        (Strings.Get("Token_CurrentStreak"), Days(activity?.CurrentStreakDays)),
        (Strings.Get("Token_LongestStreak"), Days(activity?.LongestStreakDays))
    ];

    private static string? Number(long? value) => value?.ToString("N0", CultureInfo.CurrentCulture);

    private static string? Days(long? days) => days is null ? null : Strings.Format("Token_Days", Number(days));

    private static string? Duration(long? seconds)
    {
        if (seconds is not { } value || value < 0 || value > TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerSecond)
        {
            return null;
        }

        var duration = TimeSpan.FromSeconds(value);
        return duration.TotalHours >= 1
            ? Strings.Format("Token_DurationHoursMinutes", (int)duration.TotalHours, duration.Minutes)
            : Strings.Format("Token_DurationMinutes", Math.Max(1, (int)Math.Ceiling(duration.TotalMinutes)));
    }
}
