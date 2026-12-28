using System.Globalization;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;

namespace StellaTide.Views.ViewModels;

internal enum UsageAnalysisRange { Today, Last7Days, Last28Days }

internal sealed record UsageAnalysisMetric(string Label, string Value, bool Detail, bool Money);

internal sealed record UsageAnalysisPresentation(
    QuotaSource Source, UsageAnalysisRange Range, string Title, string TodayLabel, string WeekLabel, string PeriodLabel,
    string HitRateLabel, string HitRate, double? HitFraction, IReadOnlyList<UsageAnalysisMetric> Metrics,
    string ScopeNote, string Coverage, string Assumptions)
{
    private const string Unknown = "—";

    internal static UsageAnalysisPresentation From(UsageAnalysisSnapshot? snapshot, UsageAnalysisRange range,
        DateOnly today, QuotaSource source = QuotaSource.Codex)
    {
        var days = range switch
        {
            UsageAnalysisRange.Today => 1,
            UsageAnalysisRange.Last7Days => 7,
            UsageAnalysisRange.Last28Days => TokenActivitySummary.HistoryDays,
            _ => throw new ArgumentOutOfRangeException(nameof(range))
        };
        var totals = default(UsageTotals);
        var partial = false;
        if (snapshot is { Scope: UsageAnalysisScope.Local } && snapshot.Source == source)
        {
            partial = snapshot.ThroughDate != today || snapshot.IsPartial &&
                (snapshot.MissingThrough is not { } missing || today.DayNumber - missing.DayNumber < days);
            foreach (var day in snapshot.Days)
            {
                if (day.Date <= today && day.Date <= snapshot.ThroughDate &&
                    today.DayNumber - day.Date.DayNumber < days)
                    totals = totals.Add(day.Totals);
            }
        }

        // A day with 10 input tokens must not count as much as one with a million.
        double? hit = totals is { Input: > 0 and { } input, CachedInput: { } read } ? (double)read / input : null;
        var profile = TokenSourceProfile.For(source);
        var coverage = totals.Samples == 0
            ? Strings.Get(partial ? "Analysis_Incomplete" : "Analysis_Empty")
            : Strings.Format(profile.CoverageKey, totals.PricedSamples, totals.Samples);
        if (partial && totals.Samples > 0) coverage = Strings.Format("Analysis_Partial", coverage);
        return new(source, range, Strings.Get("Usage_SectionUsageAnalysis"), Strings.Get("Analysis_Today"),
            Strings.Get("Analysis_Week"), Strings.Get("Analysis_Period"), Strings.Get("Analysis_HitRate"),
            hit?.ToString("0.#%", CultureInfo.CurrentCulture) ?? Unknown, hit,
            [
                Tokens("Analysis_Input", totals.Input),
                Tokens("Analysis_Read", totals.CachedInput, detail: true),
                Tokens("Analysis_Miss", totals.Input - totals.CachedInput, detail: true),
                Tokens("Analysis_Write", totals.CacheWriteInput, detail: true),
                Tokens("Analysis_Output", totals.Output),
                Tokens("Analysis_Reasoning", totals.ReasoningOutput, detail: true),
                new(Strings.Get("Analysis_Cost"), Dollars(totals.CostUsd), false, true),
                new(Strings.Get("Analysis_Savings"), Dollars(totals.SavingsUsd), false, true)
            ],
            Strings.Get(profile.ScopeKey), coverage, Strings.Get(profile.AssumptionsKey));
    }

    private static UsageAnalysisMetric Tokens(string key, long? count, bool detail = false) =>
        new(Strings.Get(key), count?.ToString(count >= 1_000_000_000_000 ? "0.##E+0" : "N0",
            CultureInfo.CurrentCulture) ?? Unknown, detail, false);

    private static string Dollars(decimal? value)
    {
        if (value is not { } amount) return Unknown;
        var magnitude = Math.Abs(amount);
        // Preserve the sign of a small net cache cost, even below one cent.
        var format = magnitude switch
        {
            >= 1_000_000_000 => "$0.##E+0",
            >= 1 => "$#,##0.00",
            > 0 and < 0.0001m => "$0.00########",
            _ => "$0.00##"
        };
        return amount.ToString(format, CultureInfo.CurrentCulture);
    }
}
