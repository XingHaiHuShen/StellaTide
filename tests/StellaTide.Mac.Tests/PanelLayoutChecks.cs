using StellaTide.Mac.Views;

namespace StellaTide.Mac.Tests;

internal static class PanelLayoutChecks
{
    internal static Control Button(PanelLayout layout, Command action) =>
        Assert.Single(layout.Parts.OfType<Control>(), control => control.Action == action);

    internal static void CheckBounds(PanelLayout page)
    {
        Assert.InRange(page.Height, 1, 600);
        CheckDocumentBounds(page);
    }

    internal static void CheckDocumentBounds(PanelLayout page)
    {
        foreach (var part in page.Parts)
        {
            var box = part.Bounds;
            Assert.True(box.Width > 0 && box.Height > 0);
            Assert.InRange(box.X, 0, PanelLayout.Width - box.Width);
            Assert.InRange(box.Y, 0, page.Height - box.Height);
            Assert.DoesNotContain(page.Parts, other => !ReferenceEquals(part, other) &&
                other.Bounds.X < box.X + box.Width && box.X < other.Bounds.X + other.Bounds.Width &&
                other.Bounds.Y < box.Y + box.Height && box.Y < other.Bounds.Y + other.Bounds.Height);
        }
    }
}
