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
        Action<Exception> reportError,
        ISessionActivityPlugin? sessionActivity = null) => new(
            preferences.Load(),
            preferences.Save,
            reportError,
            new DetailedPluginDefinition(
                PluginOption.Overview,
                PluginSection.Bind(quota, () => new DetailedOverviewSection(), model => model, showsWarning: true)),
            new DetailedPluginDefinition(
                PluginOption.CreditsAndLimits,
                PluginSection.Bind(quota, resets.CreateView, model => model.HasAccountMetrics ? model : null),
                PluginSection.Bind(quota, () => new DetailedModelLimitsSection(),
                    model => model.HasModelLimits ? model : null, trailing: true))
            {
                HasOpenDialog = () => resets.IsDialogOpen
            },
            new DetailedPluginDefinition(
                PluginOption.TokenActivity,
                PluginSection.Bind(tokens, () => new DetailedTokenActivitySection(),
                    summary => summary is null ? null : new TokenActivityViewModel(summary))))
        {
            SessionActivity = sessionActivity
        };
}
