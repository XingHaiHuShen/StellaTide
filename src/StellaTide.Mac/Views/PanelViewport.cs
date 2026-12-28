using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Views;

internal static class PanelViewport
{
    // AppKit reports both frames in screen points, even on mixed-DPI displays.
    // An auto-hidden menu bar can overlap the top of the visible frame.
    internal static int AvailableHeight(Rect visible, double? anchorBottom = null)
    {
        if (!double.IsFinite(visible.Height) || visible.Height <= 0) return 600;
        double height = visible.Height;
        if (anchorBottom is { } bottom && bottom > visible.Y)
            height = Math.Min(height, bottom - visible.Y);
        return (int)Math.Clamp(height - 24, 1, 600); // Popover arrow and border.
    }

    internal static int Height(int documentHeight, int availableHeight) =>
        Math.Clamp(availableHeight, 1, documentHeight);

    // NSView is unflipped. The distance from the top is the inverse of the
    // clip origin. Clamp elastic overscroll and offsets from a taller page.
    internal static double OppositeOffset(double document, double viewport, double offset) =>
        Math.Max(0, document - viewport - Math.Max(0, offset));

    internal static int RestoredFocus(PanelLayout layout, Part previous)
    {
        // A new reset card can occupy exactly the same place as the old one.
        // Never transfer keyboard focus from one card to another.
        return layout.Parts.FindIndex(part => (previous, part) switch
        {
            (Control { Action: Command.UseReset or Command.ToggleAutoReset }, Control { Enabled: true }) => part == previous,
            (Control { Action: Command.EnableLogin or Command.DisableLogin } old,
                Control { Action: Command.EnableLogin or Command.DisableLogin, Enabled: true } button) =>
                old.Checked.HasValue == button.Checked.HasValue,
            (Control old, Control { Enabled: true } button) => old.Action == button.Action,
            (PluginSwitch old, PluginSwitch { Enabled: true } toggle) => old.Id == toggle.Id,
            (AnalysisRangePicker old, AnalysisRangePicker { Enabled: true } picker) => old.Source == picker.Source,
            (ChannelPicker, ChannelPicker { Enabled: true }) => true,
            (GeneralPicker old, GeneralPicker { Enabled: true } picker) => old.Option == picker.Option,
            (CreditLink, CreditLink { Enabled: true }) => true,
            (CreditLink, Control { Action: Command.Credits, Enabled: true }) => true,
            (Control { Action: Command.Credits }, CreditLink { Enabled: true }) => true,
            _ => false
        });
    }
}
