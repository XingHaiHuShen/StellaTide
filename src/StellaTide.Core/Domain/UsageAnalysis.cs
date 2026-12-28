namespace StellaTide.Domain;

internal sealed record DailyUsageAnalysis(DateOnly Date, UsageTotals Totals);

// Cache reads and writes are disjoint parts of input. Reasoning is part of output.
internal readonly record struct UsageBreakdown(
    long Total, long? Input, long? CachedInput, long? CacheWriteInput, long? Output, long? ReasoningOutput)
{
    internal UsageBreakdown Validated()
    {
        var input = Bounded(Input, Total);
        var output = Bounded(Output, Total);
        if (input.HasValue && output.HasValue && input != Total - output)
            return new(Total, null, null, null, null, null);

        var read = Bounded(CachedInput, input);
        var write = Bounded(CacheWriteInput, input);
        if (read > input - write) read = write = null;
        return new(Total, input, read, write, output, Bounded(ReasoningOutput, output));

        static long? Bounded(long? value, long? parent) =>
            value >= 0 && value <= parent ? value : null;
    }
}

// A missing field makes that metric unknown for the whole period. Money is
// different: report the sum for the explicitly identified, priced subset.
internal readonly record struct UsageTotals(
    long Samples, long? Total, long? Input, long? CachedInput, long? CacheWriteInput,
    long? Output, long? ReasoningOutput, long PricedSamples, decimal? CostUsd, decimal? SavingsUsd)
{
    internal static UsageTotals FromSample(UsageBreakdown usage, (decimal CostUsd, decimal SavingsUsd)? estimate)
    {
        if (usage.Total <= 0) return default;
        var sample = usage.Validated();
        if (sample != usage) estimate = null;
        return new(1, sample.Total, sample.Input, sample.CachedInput, sample.CacheWriteInput,
            sample.Output, sample.ReasoningOutput, estimate.HasValue ? 1 : 0,
            estimate?.CostUsd, estimate?.SavingsUsd);
    }

    internal UsageTotals Add(UsageTotals other)
    {
        if (Samples == 0) return other;
        if (other.Samples == 0) return this;

        var total = Sum(Total, other.Total);
        var priced = total.HasValue ? PricedSamples + other.PricedSamples : 0;
        return new(Samples + other.Samples, total,
            Sum(Input, other.Input), Sum(CachedInput, other.CachedInput),
            Sum(CacheWriteInput, other.CacheWriteInput), Sum(Output, other.Output),
            Sum(ReasoningOutput, other.ReasoningOutput), priced,
            priced == 0 ? null : (CostUsd ?? 0) + (other.CostUsd ?? 0),
            priced == 0 ? null : (SavingsUsd ?? 0) + (other.SavingsUsd ?? 0));

        static long? Sum(long? first, long? second) =>
            first <= long.MaxValue - second ? first + second : null;
    }
}
