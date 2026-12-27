using System.Windows;
using System.Windows.Input;

namespace StellaTide.Views.Controls;

internal partial class UsagePinButton : System.Windows.Controls.Button
{
    public static readonly DependencyProperty IsPinnedProperty = DependencyProperty.Register(
        nameof(IsPinned), typeof(bool), typeof(UsagePinButton), new PropertyMetadata(false));

    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(UsagePinButton), new PropertyMetadata(string.Empty));

    public UsagePinButton() => InitializeComponent();

    public bool IsPinned
    {
        get => (bool)GetValue(IsPinnedProperty);
        set => SetValue(IsPinnedProperty, value);
    }

    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    protected override void OnVisualParentChanged(DependencyObject oldParent)
    {
        if (oldParent is UIElement oldRow) oldRow.PreviewTouchDown -= RevealOnTouch;
        base.OnVisualParentChanged(oldParent);
        if (VisualParent is UIElement row) row.PreviewTouchDown += RevealOnTouch;
    }

    private void RevealOnTouch(object? sender, TouchEventArgs e)
    {
        // First touch reveals a hidden pin. Changing the preference takes a separate tap.
        if (IsVisible && !IsHitTestVisible && Focus()) e.Handled = true;
    }
}
