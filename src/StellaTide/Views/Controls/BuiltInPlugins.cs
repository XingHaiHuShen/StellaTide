using StellaTide.Application.Plugins;
using StellaTide.Domain;
using StellaTide.Infrastructure.Settings;
using StellaTide.Views.ViewModels;

namespace StellaTide.Views.Controls;

internal static class BuiltInPlugins
{
    public static DetailedPluginCatalog Create(
        DetailedViewSectionsStore preferences,
        DataFeed<UsageWidgetViewModel> quota,
        DataFeed<TokenActivitySummary?> tokens,
        RateLimitResetController resets,
        Action<Exception> reportError) => new(
            preferences.Load(),
            preferences.Save,
            reportError,
            new DetailedPluginDefinition(
                new PluginOption(1, "Usage_SectionOverview"),
                PluginSection.Bind(quota, () => new DetailedOverviewSection(), model => model, showsWarning: true)),
            new DetailedPluginDefinition(
                new PluginOption(2, "Usage_SectionCreditsLimits"),
                PluginSection.Bind(quota, resets.CreateView, model => model.HasAccountMetrics ? model : null),
                PluginSection.Bind(quota, () => new DetailedModelLimitsSection(),
                    model => model.HasModelLimits ? model : null, trailing: true))
            {
                HasOpenDialog = () => resets.IsDialogOpen
            },
            new DetailedPluginDefinition(
                new PluginOption(4, "Usage_SectionTokenActivity"),
                PluginSection.Bind(tokens, () => new DetailedTokenActivitySection(),
                    summary => summary is null ? null : new TokenActivityViewModel(summary))));
}
