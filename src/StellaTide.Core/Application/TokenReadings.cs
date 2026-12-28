using StellaTide.Application.Plugins;
using StellaTide.Domain;

namespace StellaTide.Application;

internal enum UsageAnalysisScope { Local }

internal sealed record UsageAnalysisSnapshot(
    QuotaSource Source, UsageAnalysisScope Scope, DateOnly ThroughDate,
    IReadOnlyList<DailyUsageAnalysis> Days, bool IsPartial = false, DateOnly? MissingThrough = null)
{
    internal bool HasSameData(UsageAnalysisSnapshot? other) =>
        other != null && (this with { Days = other.Days }) == other && Days.SequenceEqual(other.Days);
}

// A daily chart can be collected without analysis. Tag the reader's output
// even then, so a mismatched adapter cannot relabel another client's counts.
internal sealed record LocalTokenReading(
    QuotaSource Source, IReadOnlyList<DailyTokenUsage> Daily, UsageAnalysisSnapshot? Analysis);

internal enum TokenHistoryMode { AccountWithLocalFallback, LocalWindow }

internal delegate (decimal CostUsd, decimal SavingsUsd)? EstimateUsage(UsageBreakdown usage, string? model);

// All source-specific choices for the shared history projection live here.
// A new source must choose an explicit scope before it can display either module.
internal sealed record TokenSourceProfile(
    QuotaSource Id, TokenHistoryMode History, string ScopeKey, string CoverageKey, string AssumptionsKey,
    EstimateUsage? Estimate)
{
    internal static readonly TokenSourceProfile Codex = new(QuotaSource.Codex,
        TokenHistoryMode.AccountWithLocalFallback, "Analysis_Scope", "Analysis_Priced", "Analysis_Assumptions",
        CodexApiRates.Estimate);
    internal static readonly TokenSourceProfile Antigravity = new(QuotaSource.Antigravity,
        TokenHistoryMode.LocalWindow, "Analysis_AgyScope", "Analysis_AgyPriced", "Analysis_AgyAssumptions",
        AntigravityApiRates.Estimate);

    internal static TokenSourceProfile For(QuotaSource source) => source switch
    {
        QuotaSource.Codex => Codex,
        QuotaSource.Antigravity => Antigravity,
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    internal UsageTotals Analyze(UsageBreakdown usage, string? model) =>
        UsageTotals.FromSample(usage, Estimate?.Invoke(usage, model));

    internal TokenReadings Project(TokenModules modules, LocalTokenReading local, DateOnly today,
        TokenActivitySummary? account = null)
    {
        if (local.Source != Id || local.Analysis is { } detail && detail.Source != Id)
            return new(null, null, Id);
        var activity = !modules.Activity ? null : History switch
        {
            TokenHistoryMode.AccountWithLocalFallback => TokenActivitySummary.CombineDailyUsage(account, local.Daily, today),
            TokenHistoryMode.LocalWindow => TokenActivitySummary.LocalWindow(local.Daily, today),
            _ => throw new InvalidOperationException()
        };
        return new(activity, modules.Analysis ? local.Analysis : null, Id);
    }
}

internal readonly record struct TokenReadings(
    TokenActivitySummary? Activity, UsageAnalysisSnapshot? Analysis, QuotaSource Source = QuotaSource.Codex)
{
    internal TokenReadings For(QuotaSource source) =>
        Source == source && (Analysis == null || Analysis.Source == source) ? this : new(null, null, source);

    // Local scans rebuild small daily arrays. Their identity must not force a
    // panel redraw or disturb a keyboard selection every five seconds.
    internal bool HasSameData(TokenReadings other) =>
        Source == other.Source &&
        (Activity == other.Activity || Activity is { } chart && other.Activity is { } oldChart &&
            (chart with { DailyUsage = oldChart.DailyUsage }) == oldChart &&
            chart.DailyUsage.SequenceEqual(oldChart.DailyUsage)) &&
        (Analysis == other.Analysis || Analysis?.HasSameData(other.Analysis) == true);
}

internal readonly record struct TokenModules(bool Activity, bool Analysis)
{
    internal static TokenModules From(PluginSelection selection) =>
        new(selection.IsEnabled(PluginOption.TokenActivity.Id), selection.IsEnabled(PluginOption.UsageAnalysis.Id));
}
