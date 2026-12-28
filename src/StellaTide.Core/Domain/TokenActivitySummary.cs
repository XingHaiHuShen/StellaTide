namespace StellaTide.Domain;

internal sealed record TokenWindowMetrics(long? Total, long? Peak, long? ActiveDays);

public sealed record TokenActivitySummary(
    long? LifetimeTokens,
    long? PeakDailyTokens,
    long? LongestRunningTurnSeconds,
    long? CurrentStreakDays,
    long? LongestStreakDays,
    IReadOnlyList<DailyTokenUsage> DailyUsage)
{
    internal const int HistoryDays = 28;

    public DateOnly? WindowEndDate { get; init; }
    internal TokenWindowMetrics? WindowMetrics { get; init; }

    // A provider with a local calendar but no account history must never label
    // the visible four weeks as a lifetime total or an account record.
    internal static TokenActivitySummary LocalWindow(IReadOnlyList<DailyTokenUsage> daily, DateOnly throughDate)
    {
        var window = CombineDailyUsage(null, daily, throughDate) ??
            new TokenActivitySummary(null, null, null, null, null, []) { WindowEndDate = throughDate };
        long? total = null, peak = null, active = null;
        if (window.DailyUsage.Count != 0)
        {
            total = peak = active = 0;
            foreach (var day in window.DailyUsage)
            {
                total = total <= long.MaxValue - day.Tokens ? total + day.Tokens : null;
                if (day.Tokens > peak) peak = day.Tokens;
                if (day.Tokens > 0) active++;
            }
        }
        return window with { WindowMetrics = new(total, peak, active) };
    }

    internal static TokenActivitySummary? CombineDailyUsage(
        TokenActivitySummary? account,
        IReadOnlyList<DailyTokenUsage> local,
        DateOnly throughDate)
    {
        var firstDate = DateOnly.FromDayNumber(Math.Max(0, throughDate.DayNumber + 1 - HistoryDays));
        var daily = new SortedDictionary<DateOnly, DailyTokenUsage>();
        AddUsage(local, TokenUsageSource.Local);
        if (account is not null)
        {
            AddUsage(account.DailyUsage, TokenUsageSource.Account);
        }

        if (account is null && daily.Count == 0)
        {
            return null;
        }

        return (account ?? new(null, null, null, null, null, [])) with
        {
            DailyUsage = daily.Values.ToArray(),
            WindowEndDate = throughDate
        };

        void AddUsage(IReadOnlyList<DailyTokenUsage> usage, TokenUsageSource source)
        {
            foreach (var entry in usage)
            {
                if (entry.Date >= firstDate && entry.Date <= throughDate && entry.Tokens >= 0)
                {
                    daily[entry.Date] = entry with { Source = source };
                }
            }
        }
    }
}
