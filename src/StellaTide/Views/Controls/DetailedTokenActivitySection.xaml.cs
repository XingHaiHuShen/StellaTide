namespace StellaTide.Views.Controls;

public partial class DetailedTokenActivitySection : System.Windows.Controls.UserControl
{
    public DetailedTokenActivitySection()
    {
        InitializeComponent();
        // The host keeps receiving readings while hidden. Bind the 28 bars only when
        // visible, and release the previous reading immediately on disable or failure.
        DataContextChanged += (_, args) =>
        {
            if (IsVisible || args.NewValue is null)
            {
                ChartContent.DataContext = args.NewValue;
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                ChartContent.DataContext = DataContext;
            }
        };
    }
}
