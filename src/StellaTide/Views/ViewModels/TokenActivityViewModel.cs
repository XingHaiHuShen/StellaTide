using System.Globalization;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;

namespace StellaTide.Views.ViewModels;

public sealed class TokenActivityViewModel(TokenActivitySummary activity)
{
    private readonly string _language = Strings.Current.Culture.Name;
    private readonly QuotaSource _source = QuotaSource.Codex;

    internal TokenActivityViewModel(TokenActivitySummary activity, QuotaSource source) : this(activity) =>
        _source = source;

    // A shared feed may publish new analysis with an equivalent daily array.
    private TokenReadings Chart => new(activity, null, _source);
    internal bool HasSameChart(TokenActivityViewModel other) =>
        _language == other._language && Chart.HasSameData(other.Chart);

    // The feed stays active when the chart is hidden. Format only readings the view displays.
    private IReadOnlyList<DetailMetricViewModel>? _metrics;
    private IReadOnlyList<DailyUsageBarViewModel>? _dailyBars;

    public string ScopeText => Strings.Get(activity.WindowMetrics is null
        ? "Usage_NotQuotaConsumption" : "Token_ChartSourceLocal");

    public IReadOnlyList<DetailMetricViewModel> Metrics => _metrics ??= BuildMetrics(activity);

    public IReadOnlyList<DailyUsageBarViewModel> DailyBars => _dailyBars ??= BuildDailyBars(activity);

    public bool HasDailyUsage => DailyBars.Any(bar => bar.HasUsage);

    private static List<DetailMetricViewModel> BuildMetrics(TokenActivitySummary activity)
    {
        var metrics = new List<DetailMetricViewModel>();
        foreach (var (label, value) in TokenActivityPresentation.Metrics(activity))
        {
            if (value is not null)
            {
                metrics.Add(new(label, value));
            }
        }
        return metrics;
    }

    private static DailyUsageBarViewModel[] BuildDailyBars(TokenActivitySummary activity)
    {
        if (activity.WindowEndDate is null && activity.DailyUsage.Count == 0)
        {
            return Array.Empty<DailyUsageBarViewModel>();
        }

        var endDate = activity.WindowEndDate ?? activity.DailyUsage.Max(item => item.Date);
        var days = TokenActivityPresentation.Calendar(activity.DailyUsage, endDate, out var maximum);
        return days.Select(day => CreateDailyBar(day.Date, day.Usage, maximum)).ToArray();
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
}
