using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using StellaTide.Application;
using StellaTide.Localization;
using Binding = System.Windows.Data.Binding;
using CheckBox = System.Windows.Controls.CheckBox;

namespace StellaTide.Views.Controls;

public partial class SourceSetupView : System.Windows.Controls.UserControl
{
    private SourcePreferences _draft = SourcePreferences.NewInstall;

    public SourceSetupView() => InitializeComponent();

    internal event Action<SourcePreferences>? Completed;

    internal void ShowError()
    {
        // Before the first submission, the failure is loading the source preferences.
        if (!IsEnabled)
            SetupError.SetBinding(TextBlock.TextProperty, new Binding("[Sources_SetupError]")
            {
                Source = Strings.Current,
                Mode = BindingMode.OneWay
            });
        IsEnabled = true;
        SetupError.Visibility = Visibility.Visible;
        SetupError.BringIntoView();
    }

    private void Choice_OnChanged(object sender, RoutedEventArgs e)
    {
        var source = sender == ChooseCodex ? QuotaSource.Codex : QuotaSource.Antigravity;
        _draft = _draft.Enable(source, ((CheckBox)sender).IsChecked == true);
        SetupDone.IsEnabled = _draft.HasAny;
    }

    private void Complete_OnClick(object sender, RoutedEventArgs e)
    {
        if (!IsEnabled || (sender == SetupDone && !_draft.HasAny) || Completed is not { } complete) return;
        var choice = sender == SetupDone ? _draft : SourcePreferences.NewInstall;
        IsEnabled = false;
        SetupError.Visibility = Visibility.Collapsed;
        complete(choice with { SetupComplete = true });
    }
}
