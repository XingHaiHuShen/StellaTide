using StellaTide.Views.ViewModels;

namespace StellaTide.Views.Controls;

public partial class DetailedTokenActivitySection : System.Windows.Controls.UserControl
{
    public DetailedTokenActivitySection()
    {
        InitializeComponent();
        // The host keeps receiving readings while hidden. Bind the 28 bars only when
        // visible, and release the previous reading immediately on disable or failure.
        DataContextChanged += (_, _) => UpdateChart();
        IsVisibleChanged += (_, _) => UpdateChart();
    }

    private void UpdateChart()
    {
        var next = DataContext as TokenActivityViewModel;
        if (next != null && (!IsVisible ||
            ChartContent.DataContext is TokenActivityViewModel current && current.HasSameChart(next))) return;
        ChartContent.DataContext = next;
    }
}
