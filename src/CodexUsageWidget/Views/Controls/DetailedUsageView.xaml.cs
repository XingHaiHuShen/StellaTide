using System.Windows;
using CodexUsageWidget.Infrastructure.Settings;
using CodexUsageWidget.Views.ViewModels;

namespace CodexUsageWidget.Views.Controls;

public partial class DetailedUsageView : System.Windows.Controls.UserControl
{
    private readonly (DetailedPluginDefinition Definition, FrameworkElement View)[] _plugins;
    private readonly DetailedCreditsAndLimitsSection _creditsAndLimits;
    private DetailedViewSections _enabledSections = DetailedViewSections.All;

    public DetailedUsageView()
    {
        InitializeComponent();

        _plugins = DetailedPluginCatalog.All
            .Select(definition => (Definition: definition, View: definition.CreateView()))
            .ToArray();
        foreach (var (_, view) in _plugins)
        {
            PluginHost.Children.Add(view);
        }

        _creditsAndLimits = _plugins.Select(plugin => plugin.View).OfType<DetailedCreditsAndLimitsSection>().Single();
        _creditsAndLimits.ResetUseRequested += (_, args) => ResetUseRequested?.Invoke(this, args);
        DataContextChanged += (_, _) => UpdatePluginVisibility();
        UpdatePluginVisibility();
    }

    public event EventHandler<RateLimitResetRequestedEventArgs>? ResetUseRequested;

    public event EventHandler? PluginSettingsRequested;

    public void SetEnabledSections(DetailedViewSections sections)
    {
        _enabledSections = sections & DetailedViewSections.All;
        UpdatePluginVisibility();
    }

    public void ScrollToTop() => Dispatcher.BeginInvoke(
        () =>
        {
            UpdateLayout();
            DetailsScrollViewer.ScrollToHome();
        },
        System.Windows.Threading.DispatcherPriority.ContextIdle);

    public double VerticalOffset => DetailsScrollViewer.VerticalOffset;

    public void RestoreVerticalOffset(double offset) => Dispatcher.BeginInvoke(
        () =>
        {
            if (IsVisible)
            {
                UpdateLayout();
                DetailsScrollViewer.ScrollToVerticalOffset(offset);
            }
        },
        System.Windows.Threading.DispatcherPriority.ContextIdle);

    public void SetResetUsePending(bool pending) => _creditsAndLimits.SetResetUsePending(pending);

    private void UpdatePluginVisibility()
    {
        var viewModel = DataContext as UsageWidgetViewModel;
        var showModelLimits = IsSectionEnabled(DetailedViewSections.CreditsAndLimits) &&
            viewModel?.HasModelLimits == true;
        var hasVisibleSections = showModelLimits;
        foreach (var (definition, view) in _plugins)
        {
            var isVisible = IsSectionEnabled(definition.Id) && definition.IsAvailable(viewModel);
            view.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
            hasVisibleSections |= isVisible;
        }

        ModelLimitsSection.Visibility = showModelLimits ? Visibility.Visible : Visibility.Collapsed;
        StandaloneWarning.Visibility = !IsSectionEnabled(DetailedViewSections.Overview) && viewModel?.HasWarning == true
            ? Visibility.Visible
            : Visibility.Collapsed;
        AllDisabledPanel.Visibility = _enabledSections == DetailedViewSections.None
            ? Visibility.Visible
            : Visibility.Collapsed;
        NoDataMessage.Visibility = _enabledSections != DetailedViewSections.None && !hasVisibleSections
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private bool IsSectionEnabled(DetailedViewSections section) =>
        (_enabledSections & section) != DetailedViewSections.None;

    private void OpenPluginSettingsButton_OnClick(object sender, RoutedEventArgs e) =>
        PluginSettingsRequested?.Invoke(this, EventArgs.Empty);
}
