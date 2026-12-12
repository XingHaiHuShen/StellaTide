using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

public sealed class ThemePreferenceResolverTests
{
    [Theory]
    [InlineData(ThemePreference.System, true, EffectiveTheme.Light)]
    [InlineData(ThemePreference.System, false, EffectiveTheme.Dark)]
    [InlineData(ThemePreference.Light, false, EffectiveTheme.Light)]
    [InlineData(ThemePreference.Dark, true, EffectiveTheme.Dark)]
    public void ResolveUsesPreferenceOrAppTheme(
        ThemePreference preference,
        bool appsUseLightTheme,
        EffectiveTheme expected)
    {
        Assert.Equal(
            expected,
            ThemePreferenceResolver.Resolve(preference, appsUseLightTheme));
    }
}
