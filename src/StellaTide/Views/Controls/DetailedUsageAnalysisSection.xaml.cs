using System.Windows;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Views.ViewModels;

namespace StellaTide.Views.Controls;

public partial class DetailedUsageAnalysisSection : System.Windows.Controls.UserControl
{
    private readonly QuotaSource _source;
    private UsageAnalysisRange _range = UsageAnalysisRange.Today;

    internal static PluginSection Bind(DataFeed<TokenReadings> tokens) =>
        PluginSection.Bind(tokens, () => new DetailedUsageAnalysisSection(QuotaSource.Codex),
            reading => new Reading(reading.For(QuotaSource.Codex).Analysis), initial: new Reading(null));

    internal DetailedUsageAnalysisSection(QuotaSource source)
    {
        // Each enabled source owns its picker. Retiring a section drops its range and reading.
        _source = source;
        InitializeComponent();
        Today.IsChecked = true;
        DataContextChanged += (_, _) => Render();
        IsVisibleChanged += (_, _) => Render();
    }

    internal void ShowReading(UsageAnalysisSnapshot? snapshot) => DataContext = new Reading(snapshot);

    private void Range_OnChecked(object sender, RoutedEventArgs e)
    {
        if (DataContext is not Reading) return;
        _range = sender == Week ? UsageAnalysisRange.Last7Days :
            sender == Period ? UsageAnalysisRange.Last28Days : UsageAnalysisRange.Today;
        Render();
    }

    private void Render()
    {
        AnalysisContent.DataContext = IsVisible && DataContext is Reading reading
            ? UsageAnalysisPresentation.From(reading.Snapshot, _range, DateOnly.FromDateTime(DateTime.Today), _source)
            : null;
    }

    private sealed record Reading(UsageAnalysisSnapshot? Snapshot);
}
