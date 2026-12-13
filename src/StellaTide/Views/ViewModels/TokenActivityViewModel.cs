using System.Globalization;
using StellaTide.Domain;
using StellaTide.Localization;

namespace StellaTide.Views.ViewModels;

public sealed class TokenActivityViewModel(TokenActivitySummary activity)
{
    // The feed stays active when the chart is hidden. Format only readings the view displays.
    private IReadOnlyList<DetailMetricViewModel>? _metrics;
    private IReadOnlyList<DailyUsageBarViewModel>? _dailyBars;

    public IReadOnlyList<DetailMetricViewModel> Metrics => _metrics ??= BuildMetrics(activity);

    public IReadOnlyList<DailyUsageBarViewModel> DailyBars => _dailyBars ??= BuildDailyBars(activity);

    public bool HasDailyUsage => DailyBars.Any(bar => bar.HasUsage);

    private static List<DetailMetricViewModel> BuildMetrics(TokenActivitySummary activity)
    {
        var metrics = new List<DetailMetricViewModel>();
        AddMetric(metrics, Strings.Get("Token_Lifetime"), FormatNumber(activity.LifetimeTokens));
        AddMetric(metrics, Strings.Get("Token_PeakDaily"), FormatNumber(activity.PeakDailyTokens));
        AddMetric(
            metrics,
            Strings.Get("Token_LongestTurn"),
            activity.LongestRunningTurnSeconds is { } seconds &&
                seconds >= 0 && seconds <= TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerSecond
                ? FormatDuration(seconds)
                : null);
        AddMetric(
            metrics,
            Strings.Get("Token_CurrentStreak"),
            activity.CurrentStreakDays is { } currentStreak
                ? Strings.Format("Token_Days", currentStreak.ToString("N0", CultureInfo.CurrentCulture))
                : null);
        AddMetric(
            metrics,
            Strings.Get("Token_LongestStreak"),
            activity.LongestStreakDays is { } longestStreak
                ? Strings.Format("Token_Days", longestStreak.ToString("N0", CultureInfo.CurrentCulture))
                : null);
        return metrics;
    }

    private static DailyUsageBarViewModel[] BuildDailyBars(TokenActivitySummary activity)
    {
        if (activity.WindowEndDate is null && activity.DailyUsage.Count == 0)
        {
            return Array.Empty<DailyUsageBarViewModel>();
        }

        var endDate = activity.WindowEndDate ?? activity.DailyUsage.Max(item => item.Date);
        var firstDay = Math.Max(DateOnly.MinValue.DayNumber, endDate.DayNumber - TokenActivitySummary.HistoryDays + 1);
        var usageByDay = new Dictionary<int, DailyTokenUsage>();
        foreach (var usage in activity.DailyUsage)
        {
            var day = usage.Date.DayNumber;
            if (day >= firstDay && day <= endDate.DayNumber)
            {
                usageByDay[day] = usage;
            }
        }

        var maximum = usageByDay.Count == 0
            ? 1L
            : Math.Max(1L, usageByDay.Values.Max(usage => usage.Tokens));
        return Enumerable.Range(firstDay, endDate.DayNumber - firstDay + 1)
            .Select(day => CreateDailyBar(
                DateOnly.FromDayNumber(day),
                usageByDay.GetValueOrDefault(day),
                maximum))
            .ToArray();
    }

    private static DailyUsageBarViewModel CreateDailyBar(DateOnly date, DailyTokenUsage? usage, long maximum)
    {
        var culture = CultureInfo.CurrentCulture;
        var dateText = date.ToString("dddd, MMMM d", culture);
        if (usage is null)
        {
            return new DailyUsageBarViewModel(
                3d,
                dateText,
                Strings.Get("Token_ChartUnavailable"),
                SourceText: null,
                PeakComparisonText: null);
        }

        var sourceKey = usage.Source == TokenUsageSource.Local
            ? "Token_ChartSourceLocal"
            : "Token_ChartSourceAccount";
        return new DailyUsageBarViewModel(
            Math.Max(3d, 44d * usage.Tokens / maximum),
            dateText,
            Strings.Format("Token_Count", usage.Tokens.ToString("N0", culture)),
            Strings.Get(sourceKey),
            Strings.Format("Token_ChartPeak", Math.Round(100d * usage.Tokens / maximum)));
    }

    private static void AddMetric(
        List<DetailMetricViewModel> metrics,
        string label,
        string? value)
    {
        if (value is not null)
        {
            metrics.Add(new DetailMetricViewModel(label, value));
        }
    }

    private static string? FormatNumber(long? value) => value is null
        ? null
        : value.Value.ToString("N0", CultureInfo.CurrentCulture);

    private static string FormatDuration(long seconds)
    {
        var duration = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return duration.TotalHours >= 1
            ? Strings.Format(
                "Token_DurationHoursMinutes",
                (int)duration.TotalHours,
                duration.Minutes)
            : Strings.Format(
                "Token_DurationMinutes",
                Math.Max(1, (int)Math.Ceiling(duration.TotalMinutes)));
    }
}
