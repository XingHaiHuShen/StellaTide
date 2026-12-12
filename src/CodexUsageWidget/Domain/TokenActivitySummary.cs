namespace CodexUsageWidget.Domain;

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

    internal static TokenActivitySummary? CombineDailyUsage(
        TokenActivitySummary? account,
        IReadOnlyList<DailyTokenUsage> local,
        DateOnly throughDate)
    {
        var firstDate = throughDate.AddDays(1 - HistoryDays);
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
