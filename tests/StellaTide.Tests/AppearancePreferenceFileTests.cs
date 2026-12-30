using StellaTide.Application;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

public sealed class AppearancePreferenceFileTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("StellaTide.Appearance.");
    private string PreferencePath => Path.Combine(_root.FullName, "setting.txt");

    [Fact]
    public void AccentPaletteKeepsLegacyValuesAndDefaultsOnFailure()
    {
        var store = new AccentPaletteStore(PreferencePath);
        Check(store.Load, store.Save, AccentPalette.Blue, "blue", AccentPalette.Emerald, "emerald");
    }

    [Fact]
    public void DisplayModeKeepsLegacyValuesAndDefaultsOnFailure()
    {
        var store = new DisplayModeStore(PreferencePath);
        Check(store.Load, store.Save, WidgetDisplayMode.DesktopWidget, "widget",
            WidgetDisplayMode.TaskbarIndicator, "taskbar");
    }

    [Fact]
    public void LanguageKeepsLegacyValuesAndDefaultsOnFailure()
    {
        var store = new LanguagePreferenceStore(PreferencePath);
        Check(store.Load, store.Save, LanguagePreference.System, "system",
            LanguagePreference.SimplifiedChinese, "simplified-chinese");
    }

    [Fact]
    public void ThemeKeepsLegacyValuesAndDefaultsOnFailure()
    {
        var store = new ThemePreferenceStore(PreferencePath);
        Check(store.Load, store.Save, ThemePreference.System, "system", ThemePreference.Dark, "dark");
    }

    [Fact]
    public void TimeFormatKeepsLegacyValuesAndDefaultsOnFailure()
    {
        var store = new TimeFormatPreferenceStore(PreferencePath);
        Check(store.Load, store.Save, TimeFormatPreference.Automatic, "automatic",
            TimeFormatPreference.TwentyFourHour, "24-hour");
    }

    [Fact]
    public void DensityKeepsLegacyValuesAndDefaultsOnFailure()
    {
        var store = new WidgetDensityStore(PreferencePath);
        Check(store.Load, store.Save, WidgetDensity.Compact, "compact", WidgetDensity.Detailed, "detailed");
    }

    private void Check<T>(Func<T> load, Action<T> save, T fallback, string fallbackText, T choice, string choiceText)
    {
        Assert.Equal(fallback, load());
        File.WriteAllText(PreferencePath, "invalid");
        Assert.Equal(fallback, load());
        var legacy = $"  {choiceText.ToUpperInvariant()}\r\n";
        File.WriteAllText(PreferencePath, legacy);
        Assert.Equal(choice, load());

        using (File.Open(PreferencePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(fallback, load());
            save(fallback);
        }
        Assert.Equal(legacy, File.ReadAllText(PreferencePath));

        var file = new FileInfo(PreferencePath) { IsReadOnly = true };
        try
        {
            save(fallback);
            Assert.Equal(legacy, File.ReadAllText(PreferencePath));
        }
        finally { file.IsReadOnly = false; }

        save(fallback);
        Assert.Equal(fallbackText, File.ReadAllText(PreferencePath));
        save(choice);
        Assert.Equal(choiceText, File.ReadAllText(PreferencePath));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
