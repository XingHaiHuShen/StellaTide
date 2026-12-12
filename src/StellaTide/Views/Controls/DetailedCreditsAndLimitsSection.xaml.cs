namespace StellaTide.Views.Controls;

public partial class DetailedCreditsAndLimitsSection : System.Windows.Controls.UserControl
{
    private bool _resetDetailsExpanded;

    public DetailedCreditsAndLimitsSection()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => UpdateResetDetailsState();
    }

    public event EventHandler<RateLimitResetRequestedEventArgs>? ResetUseRequested;

    internal void BindResetAvailability(System.Windows.Data.Binding availability)
    {
        ResetCreditsItems.SetBinding(IsEnabledProperty, availability);
        ResetDetailsButton.SetBinding(IsEnabledProperty, availability);
    }

    private void ResetDetailsButton_OnClick(
        object sender,
        System.Windows.RoutedEventArgs e)
    {
        _resetDetailsExpanded = !_resetDetailsExpanded;
        UpdateResetDetailsState();
    }

    private void UpdateResetDetailsState()
    {
        if (DataContext is not ViewModels.UsageWidgetViewModel
            {
                ResetCredits.HasSelectableCredits: true
            })
        {
            _resetDetailsExpanded = false;
        }

        ResetDetailsPanel.Visibility = _resetDetailsExpanded
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;
        ResetDetailsGlyphRotation.Angle = _resetDetailsExpanded ? 180d : 0d;
        var tooltip = _resetDetailsExpanded
            ? StellaTide.Localization.Strings.Get("Usage_ResetCollapseTooltip")
            : StellaTide.Localization.Strings.Get("Usage_ResetExpandTooltip");
        ResetDetailsButton.ToolTip = tooltip;
        System.Windows.Automation.AutomationProperties.SetName(ResetDetailsButton, tooltip);
    }

    private void UseResetButton_OnClick(
        object sender,
        System.Windows.RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button
            {
                DataContext: ViewModels.RateLimitResetCreditViewModel credit
            })
        {
            ResetUseRequested?.Invoke(
                this,
                new RateLimitResetRequestedEventArgs(credit));
        }
    }
}
