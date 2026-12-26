using System.Drawing;
using StellaTide.Infrastructure.Windows;
using StellaTide.Views;

namespace StellaTide.Tests;

public sealed class WidgetPageLayoutTests
{
    [Theory]
    [InlineData(96, 0, 300, 300, 0)]
    [InlineData(120, -1250, -875, -742, -1042)]
    [InlineData(144, -1440, -990, -900, -1200)]
    [InlineData(168, 1400, 1925, 865, 565)]
    [InlineData(192, 2160, 2760, 1420, 1120)]
    public void OpeningAndClosingSettingsKeepsTheBottomOnTheCurrentMonitor(
        int dpi, int workTop, int originY, double windowTop, double expectedTop)
    {
        // A 768 DIP work area, with the window 300 DIPs below its top edge.
        var screen = new Rectangle(-1920, workTop, 1920, dpi * 8);
        var area = WindowWorkAreaProvider.GetVerticalBoundsInDips(screen, windowTop, originY, dpi / 96d);
        Assert.Equal((expectedTop, expectedTop + 768d), area);

        var bottom = windowTop + 292d;
        var settings = WidgetPageLayout.Fit(area, bottom, 580d);
        Assert.Equal((bottom - 580d, 580d), settings);
        Assert.Equal((windowTop, 292d), WidgetPageLayout.Fit(area, settings.Top + settings.Height, 292d));
    }

    [Theory]
    [InlineData(-1120, -400, -920, 520, -1120, 520)]
    [InlineData(1080, 1800, 1920, 292, 1508, 292)]
    [InlineData(-810, -450, -470, 520, -810, 360)]
    [InlineData(100, 280, 260, 292, 100, 180)]
    [InlineData(0.1, 0.9, 0.8, 236, 0.1, 0.8)]
    public void FitsThePageEvenWhenThePriorBottomOrMinimumHeightNoLongerFits(
        double top, double end, double bottom, double requested, double expectedTop, double expectedHeight)
    {
        var page = WidgetPageLayout.Fit((top, end), bottom, requested);
        Assert.Equal((expectedTop, expectedHeight), page);
    }

    [Theory]
    [InlineData(1000, 620)]
    [InlineData(640, 600)]
    [InlineData(320, 292)]
    [InlineData(180, 180)]
    public void DetailedPageLeavesItsUsualMarginsWherePossible(double available, double expected)
    {
        var desired = WidgetPageLayout.DetailedHeight(available);
        var page = WidgetPageLayout.Fit((0, available), available, desired);
        Assert.Equal(expected, page.Height);
        Assert.Equal(available, page.Top + page.Height);
    }

    [Fact]
    public void OpenPageRecoversItsIntendedHeightWhenMovingBetweenScreens()
    {
        double Height(double available, bool detailed, bool settings)
        {
            double requested = WidgetPageLayout.RequestedHeight(available, 236d, detailed, settings);
            return WidgetPageLayout.Fit((0, available), 580, requested).Height;
        }

        foreach (var detailed in new[] { false, true })
        {
            var normal = detailed ? 620d : 580d;
            Assert.Equal(normal, Height(900, detailed, true));
            Assert.Equal(360d, Height(360, detailed, true));
            Assert.Equal(normal, Height(900, detailed, true));
            Assert.Equal(180d, Height(180, detailed, false));
            Assert.Equal(detailed ? 620d : 236d, Height(900, detailed, false));
        }
    }

    [Fact]
    public void AnEmptyWorkAreaDoesNotCollapseTheWindow()
    {
        Assert.Equal((80d, 520d), WidgetPageLayout.Fit((0, 0), 600d, 520d));
    }
}
