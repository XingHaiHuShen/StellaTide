using System.Windows.Controls;

namespace StellaTide.Views.Controls;

public partial class CompactUsageView : System.Windows.Controls.UserControl
{
    public CompactUsageView()
    {
        InitializeComponent();
    }

    internal bool HideScrollBars
    {
        set => CompactScrollViewer.VerticalScrollBarVisibility = value ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
    }
}
