namespace StellaTide.Application.Plugins;

internal sealed record PluginOption(int Id, string TitleResourceKey)
{
    // These IDs are persisted. Each host registers just the features it implements.
    public static PluginOption Overview { get; } = new(1, "Usage_SectionOverview");
    public static PluginOption CreditsAndLimits { get; } = new(2, "Usage_SectionCreditsLimits");
    public static PluginOption TokenActivity { get; } = new(4, "Usage_SectionTokenActivity");
}
