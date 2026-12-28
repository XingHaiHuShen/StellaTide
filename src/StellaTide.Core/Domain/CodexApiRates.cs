namespace StellaTide.Domain;

internal static class CodexApiRates
{
    private const decimal Million = 1_000_000m;

    internal static (decimal CostUsd, decimal SavingsUsd)? Estimate(UsageBreakdown usage, string? model)
    {
        if (Standard(model) is not { } rate || usage.Total <= 0 ||
            usage.Input is not { } input || usage.CachedInput is not { } read ||
            usage.Output is not { } output || usage != usage.Validated() ||
            (read > 0 && rate.CachedInput is null))
        {
            return null;
        }

        // The entire request changes tier, including its cached input and output.
        var longContext = input > 272_000;
        if (longContext && !rate.HasLongRate) return null;
        var inputRate = rate.Input * (longContext ? 2m : 1m);
        var outputRate = rate.Output * (longContext ? 1.5m : 1m);
        var readRate = (rate.CachedInput ?? rate.Input) * (longContext ? 2m : 1m);

        var savings = read * (inputRate - readRate);
        if (rate.ChargesWrites)
        {
            // Rollouts combine write lifetimes. Assume the default 30m, charging only
            // the premium here because input already includes every cache write.
            // https://developers.openai.com/api/docs/guides/prompt-caching#cache-lifetime
            if (usage.CacheWriteInput is not { } writes) return null;
            savings -= writes * inputRate * 0.25m;
        }

        var cost = input * inputRate + output * outputRate - savings;
        return (cost / Million, savings / Million);
    }

    // Standard USD per million tokens, checked 2026-12-28. Only match published IDs.
    // https://developers.openai.com/api/docs/pricing#text-tokens
    private static Rate? Standard(string? model) => model switch
    {
        "gpt-5.3-codex" => new(1.75m, 0.175m, 14m, HasLongRate: false),
        "gpt-5.4" or "gpt-5.4-2026-03-05" => new(2.5m, 0.25m, 15m),
        "gpt-5.4-mini" or "gpt-5.4-mini-2026-03-17" => new(0.75m, 0.075m, 4.5m, HasLongRate: false),
        "gpt-5.4-nano" or "gpt-5.4-nano-2026-03-17" => new(0.2m, 0.02m, 1.25m, HasLongRate: false),
        "gpt-5.4-pro" or "gpt-5.4-pro-2026-03-05" or
        "gpt-5.5-pro" or "gpt-5.5-pro-2026-04-23" => new(30m, null, 180m),
        "gpt-5.5" or "gpt-5.5-2026-04-23" => new(5m, 0.5m, 30m),
        "gpt-5.6" or "gpt-5.6-sol" => new(5m, 0.5m, 30m, ChargesWrites: true),
        "gpt-5.6-terra" => new(2m, 0.2m, 12m, ChargesWrites: true),
        "gpt-5.6-luna" => new(0.2m, 0.02m, 1.2m, ChargesWrites: true),
        "gpt-6-astra" => new(10m, 1m, 50m, ChargesWrites: true),
        "gpt-6-sol" => new(2m, 0.2m, 10m, ChargesWrites: true),
        "gpt-6-luna" => new(0.1m, 0.01m, 0.5m, ChargesWrites: true),
        "gpt-6.1-sol" or "gpt-6.2-sol" => new(2m, 0.1m, 10m, ChargesWrites: true),
        "gpt-6.1-terra" => new(1m, 0.05m, 5m, ChargesWrites: true),
        "gpt-6.2-astra" or "gpt-6.3-astra" => new(8m, 0.4m, 40m, ChargesWrites: true),
        _ => null
    };

    private readonly record struct Rate(
        decimal Input, decimal? CachedInput, decimal Output, bool ChargesWrites = false, bool HasLongRate = true);
}
