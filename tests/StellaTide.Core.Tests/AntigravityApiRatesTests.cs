using StellaTide.Domain;

namespace StellaTide.Tests;

public sealed class AntigravityApiRatesTests
{
    private static readonly UsageBreakdown Sample = new(25_000, 20_000, 10_000, null, 5_000, 2_000);

    [Theory]
    [InlineData("gemini-4-carbon", 142_000, 38_000)]
    [InlineData("gemini-4-carbon-high", 142_000, 38_000)]
    [InlineData("gemini-4-neon", 106_500, 28_500)]
    [InlineData("gemini-4-neon-xhigh", 106_500, 28_500)]
    [InlineData("gemini-4-hydrogen", 53_250, 14_250)]
    [InlineData("gemini-4-hydrogen-medium", 53_250, 14_250)]
    [InlineData("gemini-4-hydrogen-high", 53_250, 14_250)]
    [InlineData("gemini-helium", 53_250, 14_250)]
    [InlineData("gemini-helium-low", 53_250, 14_250)]
    [InlineData("gemini-3.8-flash", 27_000, 6_750)]
    [InlineData("gemini-3.6-flash-medium", 27_000, 6_750)]
    [InlineData("gemini-3.5-flash-lite", 15_800, 2_700)]
    [InlineData("gemini-3.1-flash-lite", 10_250, 2_250)]
    [InlineData("gemini-3-flash-preview", 20_500, 4_500)]
    [InlineData("gemini-2.5-flash-lite", 3_100, 900)]
    public void StandardTextRatesCountCachedInputAndThinkingOnlyOnce(
        string model, int costMicroUsd, int savingsMicroUsd)
    {
        Assert.Equal((costMicroUsd / 1_000_000m, savingsMicroUsd / 1_000_000m),
            AntigravityApiRates.Estimate(Sample, model)!.Value);
    }

    [Theory]
    [InlineData("gemini-3.1-pro-preview")]
    [InlineData("gemini-3.1-pro-preview-customtools")]
    [InlineData("gemini-3.1-pro-high")]
    public void ProRepricesTheWholeRequestOnlyAboveTwoHundredThousandInputTokens(string model)
    {
        var atLimit = new UsageBreakdown(201_000, 200_000, 50_000, null, 1_000, null);
        var above = atLimit with { Total = 201_001, Input = 200_001 };

        Assert.Equal((0.322m, 0.09m), AntigravityApiRates.Estimate(atLimit, model)!.Value);
        Assert.Equal((0.638004m, 0.18m), AntigravityApiRates.Estimate(above, model)!.Value);
    }

    [Theory]
    [InlineData("claude-opus-5-5", 146_000, 34_000)]
    [InlineData("claude-opus-5-5-high", 146_000, 34_000)]
    [InlineData("claude-sonnet-5-5", 73_000, 17_000)]
    [InlineData("claude-sonnet-5-5-max", 73_000, 17_000)]
    public void ClaudeRequiresReportedWritesAndDeductsTheirPremiumFromSavings(
        string model, int costMicroUsd, int savingsMicroUsd)
    {
        Assert.Null(AntigravityApiRates.Estimate(Sample, model));
        var usage = Sample with { CacheWriteInput = 4_000 };
        Assert.Equal((costMicroUsd / 1_000_000m, savingsMicroUsd / 1_000_000m),
            AntigravityApiRates.Estimate(usage, model)!.Value);
    }

    [Fact]
    public void ZeroWritesAndMissingWritesHaveDifferentMeanings()
    {
        var usage = new UsageBreakdown(5_000, 5_000, 0, 0, 0, null);
        Assert.Equal((0.02m, 0m), AntigravityApiRates.Estimate(usage, "claude-opus-5-5")!.Value);
        Assert.Equal((0.025m, -0.005m),
            AntigravityApiRates.Estimate(usage with { CacheWriteInput = 5_000 }, "claude-opus-5-5")!.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("gemini-4-hydrogen-tiered-high")]
    [InlineData("gemini-4-argon")]
    [InlineData("gemini-pro-orchestrator")]
    [InlineData("gemini-3.7-flash")]
    [InlineData("gemini-3.1-pro-preview-custom")]
    [InlineData("claude-opus-5-5-xhigh")]
    [InlineData("gpt-6.3-astra")]
    public void UnknownOrRoutedModelsHaveNoPrice(string? model)
    {
        Assert.Null(AntigravityApiRates.Estimate(Sample with { CacheWriteInput = 0 }, model));
    }

    [Fact]
    public void MissingOrInvalidCountsHaveNoPrice()
    {
        const string model = "gemini-4-hydrogen";
        Assert.Null(AntigravityApiRates.Estimate(Sample with { Input = null }, model));
        Assert.Null(AntigravityApiRates.Estimate(Sample with { Output = null }, model));
        Assert.Null(AntigravityApiRates.Estimate(Sample with { CachedInput = null }, model));
        Assert.Null(AntigravityApiRates.Estimate(Sample with { CachedInput = -1 }, model));
        Assert.Null(AntigravityApiRates.Estimate(Sample with { Total = 24_999 }, model));
        Assert.Null(AntigravityApiRates.Estimate(Sample with { CacheWriteInput = long.MaxValue }, model));
    }
}
