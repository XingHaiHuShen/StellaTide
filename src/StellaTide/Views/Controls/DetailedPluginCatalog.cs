using System.Windows;
using StellaTide.Infrastructure.Settings;
using StellaTide.Views.ViewModels;

namespace StellaTide.Views.Controls;

internal sealed record DetailedPluginDefinition(
    DetailedViewSections Id,
    string TitleResourceKey,
    Func<FrameworkElement> CreateView,
    Func<UsageWidgetViewModel?, bool> IsAvailable);

internal static class DetailedPluginCatalog
{
    public static IReadOnlyList<DetailedPluginDefinition> All { get; } =
    [
        new(
            DetailedViewSections.Overview,
            "Usage_SectionOverview",
            () => new DetailedOverviewSection(),
            _ => true),
        new(
            DetailedViewSections.CreditsAndLimits,
            "Usage_SectionCreditsLimits",
            () => new DetailedCreditsAndLimitsSection(),
            model => model?.HasAccountMetrics == true),
        new(
            DetailedViewSections.TokenActivity,
            "Usage_SectionTokenActivity",
            () => new DetailedTokenActivitySection(),
            model => model?.HasTokenActivity == true)
    ];
}
