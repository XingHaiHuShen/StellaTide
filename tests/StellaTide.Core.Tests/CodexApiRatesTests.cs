using StellaTide.Domain;

namespace StellaTide.Tests;

public sealed class CodexApiRatesTests
{
    private static readonly UsageBreakdown Sample = new(2_500, 2_000, 1_000, 0, 500, 300);

    [Theory]
    [InlineData("gpt-5.3-codex", 8_925, 1_575)]
    [InlineData("gpt-5.4", 10_250, 2_250)]
    [InlineData("gpt-5.4-2026-03-05", 10_250, 2_250)]
    [InlineData("gpt-5.4-mini", 3_075, 675)]
    [InlineData("gpt-5.4-mini-2026-03-17", 3_075, 675)]
    [InlineData("gpt-5.4-nano", 845, 180)]
    [InlineData("gpt-5.4-nano-2026-03-17", 845, 180)]
    [InlineData("gpt-5.5", 20_500, 4_500)]
    [InlineData("gpt-5.5-2026-04-23", 20_500, 4_500)]
    [InlineData("gpt-5.6", 20_500, 4_500)]
    [InlineData("gpt-5.6-sol", 20_500, 4_500)]
    [InlineData("gpt-5.6-terra", 8_200, 1_800)]
    [InlineData("gpt-5.6-luna", 820, 180)]
    [InlineData("gpt-6-astra", 36_000, 9_000)]
    [InlineData("gpt-6-sol", 7_200, 1_800)]
    [InlineData("gpt-6-luna", 360, 90)]
    [InlineData("gpt-6.1-sol", 7_100, 1_900)]
    [InlineData("gpt-6.1-terra", 3_550, 950)]
    [InlineData("gpt-6.2-sol", 7_100, 1_900)]
    [InlineData("gpt-6.2-astra", 28_400, 7_600)]
    [InlineData("gpt-6.3-astra", 28_400, 7_600)]
    public void PublishedIdsPriceCacheReadsAndIncludeReasoningOnce(
        string model, int costMicroUsd, int savingsMicroUsd)
    {
        Assert.Equal((costMicroUsd / 1_000_000m, savingsMicroUsd / 1_000_000m),
            CodexApiRates.Estimate(Sample, model)!.Value);
    }

    [Fact]
    public void CrossingTheInputThresholdRepricesAllReadsWritesAndOutput()
    {
        var atLimit = new UsageBreakdown(273_000, 272_000, 200_000, 50_000, 1_000, null);
        var above = atLimit with { Total = 273_001, Input = 272_001 };

        Assert.Equal((0.796m, 1.42m), CodexApiRates.Estimate(atLimit, "gpt-6.3-astra")!.Value);
        Assert.Equal((1.572016m, 2.84m), CodexApiRates.Estimate(above, "gpt-6.3-astra")!.Value);
        Assert.Null(CodexApiRates.Estimate(above, "gpt-5.4-mini"));
    }

    [Fact]
    public void WritePremiumCanProduceNegativeSavingsBelowOneMicrodollar()
    {
        var write = new UsageBreakdown(1, 1, 0, 1, 0, null);
        Assert.Equal((0.000000125m, -0.000000025m), CodexApiRates.Estimate(write, "gpt-6-luna")!.Value);
    }

    [Fact]
    public void OnlyModelsWithAWritePremiumRequireTheWriteCount()
    {
        var usage = Sample with { CacheWriteInput = null, ReasoningOutput = null };
        Assert.Equal((0.0205m, 0.0045m), CodexApiRates.Estimate(usage, "gpt-5.5")!.Value);
        Assert.Null(CodexApiRates.Estimate(usage, "gpt-5.6"));
        Assert.Null(CodexApiRates.Estimate(usage, "gpt-6.2-sol"));
    }

    [Theory]
    [InlineData("gpt-5.4-pro")]
    [InlineData("gpt-5.4-pro-2026-03-05")]
    [InlineData("gpt-5.5-pro")]
    [InlineData("gpt-5.5-pro-2026-04-23")]
    public void ProRequiresExplicitlyZeroReads(string model)
    {
        Assert.Null(CodexApiRates.Estimate(Sample, model));
        Assert.Null(CodexApiRates.Estimate(Sample with { CachedInput = null }, model));
        Assert.Equal((0.15m, 0m), CodexApiRates.Estimate(Sample with { CachedInput = 0 }, model)!.Value);
        var large = new UsageBreakdown(302_000, 300_000, 0, null, 2_000, null);
        Assert.Equal((18.54m, 0m), CodexApiRates.Estimate(large, model)!.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("gpt-5.3-codex-spark")]
    [InlineData("gpt-5.4-2026-03-06")]
    [InlineData("gpt-6.3-astra-fast")]
    [InlineData("other/gpt-5.5")]
    public void UnknownModelOrSnapshotIsUnpriced(string? model)
    {
        Assert.Null(CodexApiRates.Estimate(Sample, model));
    }

    [Fact]
    public void MissingOrContradictoryCountsCannotProduceAPrice()
    {
        const string model = "gpt-6.2-astra";
        Assert.Null(CodexApiRates.Estimate(Sample with { Input = null }, model));
        Assert.Null(CodexApiRates.Estimate(Sample with { CachedInput = null }, model));
        Assert.Null(CodexApiRates.Estimate(Sample with { Output = null }, model));
        Assert.Null(CodexApiRates.Estimate(Sample with { Total = 2_499 }, model));
        Assert.Null(CodexApiRates.Estimate(Sample with { CachedInput = -1 }, model));
        Assert.Null(CodexApiRates.Estimate(Sample with { CacheWriteInput = 1_001 }, model));
        Assert.Null(CodexApiRates.Estimate(Sample with { CacheWriteInput = long.MaxValue }, model));
    }
}
