namespace StellaTide.Infrastructure;

// A later out-of-window timestamp must neither hide a gap in the requested
// local days nor make a complete range appear partial.
internal sealed class UsageAnalysisGaps
{
    private const int MaximumDates = 65_536;
    private HashSet<DateOnly>? _days;
    internal int Count => _days?.Count ?? 0;
    internal bool Undated { get; private set; }
    internal bool Any => Undated || Count != 0;
    internal DateOnly LastDay { get; private set; }

    internal void Add(DateOnly? day)
    {
        if (day is { } date)
        {
            // File discovery still needs the newest known day after an undated gap.
            if (date > LastDay) LastDay = date;
            if (Undated) return;
            _days ??= [];
            if (_days.Count < MaximumDates)
            {
                _days.Add(date);
                return;
            }
            if (_days.Contains(date)) return;
        }
        // A broken clock can produce arbitrarily many distinct future dates.
        // Bound even malformed input and fall back to unscoped uncertainty.
        _days = null;
        Undated = true;
    }

    internal void Prune(DateOnly firstDay)
    {
        _days?.RemoveWhere(day => day < firstDay);
        if (LastDay < firstDay) LastDay = default;
        if (Count == 0) _days = null;
    }

    internal DateOnly? LatestInRange(DateOnly firstDay, DateOnly lastDay)
    {
        if (_days is null || LastDay < firstDay) return null;
        if (LastDay <= lastDay) return LastDay;
        // The desktop ranges span at most 28 days, regardless of the number of bad dates.
        for (var number = lastDay.DayNumber; number >= firstDay.DayNumber; number--)
        {
            var day = DateOnly.FromDayNumber(number);
            if (_days.Contains(day)) return day;
        }
        return null;
    }
}
