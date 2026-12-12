using System.Drawing;
using CodexUsageWidget.Infrastructure.Settings;
using CodexUsageWidget.Infrastructure.Windows;

namespace CodexUsageWidget.Tests;

public sealed class UsageIconFactoryTests
{
    [Theory]
    [InlineData(EffectiveTheme.Light, 26, 32, 49)]
    [InlineData(EffectiveTheme.Dark, 244, 247, 255)]
    public void UsesTheTaskbarGlyphAtEachEmbeddedSize(EffectiveTheme theme, int red, int green, int blue)
    {
        foreach (var size in new[] { 16, 20, 24, 28, 32, 40, 48, 64 })
        {
            using var icon = UsageIconFactory.Create(60, theme, size);
            using var bitmap = icon.ToBitmap();

            Assert.Equal(new Size(size, size), icon.Size);
            Assert.Equal(0, bitmap.GetPixel(0, 0).A);
            Assert.Equal(Color.FromArgb(red, green, blue), bitmap.GetPixel(size / 2, size * 11 / 16));
            Assert.True(bitmap.GetPixel(size / 3, size / 4).A > 128);
        }
    }

    [Theory]
    [InlineData(null, 151, 163, 182)]
    [InlineData(10.0, 240, 112, 112)]
    [InlineData(10.1, 240, 179, 94)]
    [InlineData(25.0, 240, 179, 94)]
    [InlineData(25.1, 101, 216, 146)]
    public void RetainsTheUsageIndicatorAtSmallSize(double? remaining, int red, int green, int blue)
    {
        using var icon = UsageIconFactory.Create(remaining, EffectiveTheme.Dark, 16);
        using var bitmap = icon.ToBitmap();

        Assert.Equal(Color.FromArgb(red, green, blue), bitmap.GetPixel(13, 13));
    }
}
