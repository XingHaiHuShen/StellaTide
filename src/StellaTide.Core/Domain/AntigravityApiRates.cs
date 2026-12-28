namespace StellaTide.Domain;

internal static class AntigravityApiRates
{
    private const decimal Million = 1_000_000m;

    internal static (decimal CostUsd, decimal SavingsUsd)? Estimate(UsageBreakdown usage, string? model)
    {
        if (usage.Total <= 0 || usage.Input is not { } input || usage.CachedInput is not { } read ||
            usage.Output is not { } output || usage != usage.Validated() ||
            Standard(model, input) is not { } rate)
        {
            return null;
        }

        // The normalized output already includes thinking. Cache hits and writes
        // are disjoint parts of the full prompt used for the 3.1 Pro threshold.
        var savings = read * (rate.Input - rate.CachedInput);
        if (rate.Write is { } writeRate)
        {
            if (usage.CacheWriteInput is not { } writes) return null;
            savings -= writes * (writeRate - rate.Input);
        }

        var cost = input * rate.Input + output * rate.Output - savings;
        return (cost / Million, savings / Million);
    }

    // Fixed 2026-12-28 Standard text rates in USD per million, excluding tools and
    // storage. Match the published slugs only, never strip arbitrary routing suffixes.
    // https://antigravity.google/docs/business/models#gemini-enterprise-model-list
    // https://antigravity.google/docs/cli/headless#select-a-model-effort-or-agent
    private static Rate? Standard(string? model, long input) => model switch
    {
        // https://ai.google.dev/gemini-api/docs/pricing
        // This snapshot precedes the Jan 1 Flash increase and Jan 12 Gemini 4 write fee.
        "gemini-4-carbon" or "gemini-4-carbon-low" or "gemini-4-carbon-medium" or
        "gemini-4-carbon-high" => new(4m, 0.20m, 20m),
        "gemini-4-neon" or "gemini-4-neon-low" or "gemini-4-neon-medium" or
        "gemini-4-neon-high" or "gemini-4-neon-xhigh" => new(3m, 0.15m, 15m),
        "gemini-4-hydrogen" or "gemini-4-hydrogen-low" or "gemini-4-hydrogen-medium" or
        "gemini-4-hydrogen-high" or "gemini-4-hydrogen-xhigh" or
        "gemini-helium" or "gemini-helium-low" or "gemini-helium-medium" or
        "gemini-helium-high" or "gemini-helium-xhigh" => new(1.5m, 0.075m, 7.5m),
        "gemini-3.8-flash" or "gemini-3.8-flash-medium" or "gemini-3.8-flash-high" or
        "gemini-3.6-flash" or "gemini-3.6-flash-medium" or "gemini-3.6-flash-high" => new(0.75m, 0.075m, 3.75m),
        "gemini-3.5-flash-lite" => new(0.30m, 0.03m, 2.50m),
        "gemini-3.1-pro-preview" or "gemini-3.1-pro-preview-customtools" or "gemini-3.1-pro-high" =>
            input > 200_000 ? new(4m, 0.40m, 18m) : new(2m, 0.20m, 12m),
        "gemini-3.1-flash-lite" => new(0.25m, 0.025m, 1.50m),
        "gemini-3-flash-preview" => new(0.50m, 0.05m, 3m),
        "gemini-2.5-flash-lite" => new(0.10m, 0.01m, 0.40m),

        // https://www.anthropic.com/pricing lists the five-minute write price.
        "claude-opus-5-5" or "claude-opus-5-5-low" or "claude-opus-5-5-medium" or
        "claude-opus-5-5-high" or "claude-opus-5-5-max" => new(4m, 0.20m, 20m, 5m),
        "claude-sonnet-5-5" or "claude-sonnet-5-5-low" or "claude-sonnet-5-5-medium" or
        "claude-sonnet-5-5-high" or "claude-sonnet-5-5-max" => new(2m, 0.10m, 10m, 2.50m),
        _ => null
    };

    private readonly record struct Rate(decimal Input, decimal CachedInput, decimal Output, decimal? Write = null);
}
