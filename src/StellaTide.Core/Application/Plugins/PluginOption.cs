namespace StellaTide.Application.Plugins;

internal sealed record PluginOption(int Id, string TitleResourceKey)
{
    // These IDs are persisted. Each host registers just the features it implements.
    public static PluginOption Overview { get; } = new(1, "Usage_SectionOverview");
    public static PluginOption CreditsAndLimits { get; } = new(2, "Usage_SectionCreditsLimits");
    public static PluginOption TokenActivity { get; } = new(4, "Usage_SectionTokenActivity");
    public static PluginOption UsageAnalysis { get; } = new(8, "Usage_SectionUsageAnalysis");

    // Both settings pages use the same capabilities, even when there is no
    // running Codex catalog. A new source must opt into each supported module.
    private static readonly Dictionary<QuotaSource, IReadOnlyList<PluginOption>> BySource = new()
    {
        [QuotaSource.Codex] = [Overview, CreditsAndLimits, TokenActivity, UsageAnalysis],
        [QuotaSource.Antigravity] = [Overview, TokenActivity, UsageAnalysis]
    };

    internal static IReadOnlyList<PluginOption> ForSource(QuotaSource source) =>
        BySource.TryGetValue(source, out var options) ? options : throw new ArgumentOutOfRangeException(nameof(source));

    internal static bool IsAvailable(int id, SourcePreferences sources) =>
        BySource.Any(entry => sources.IsEnabled(entry.Key) && entry.Value.Any(option => option.Id == id));

    internal bool IsShared => BySource.Values.All(options => options.Contains(this));
}
