using StellaTide.Application;
using StellaTide.Infrastructure.Settings;
using StellaTide.Mac.Views;

namespace StellaTide.Mac;

internal enum GeneralOption { Quota, Theme, Language, Time, Source, Group, Period }

// These integer values are local to NSUserDefaults. Login belongs to macOS,
// and the live quota fallback must never replace a saved menu preference.
internal readonly record struct MacGeneralPreferences(
    MenuMode Mode = MenuMode.FiveHours,
    ThemePreference Theme = ThemePreference.System,
    LanguagePreference Language = LanguagePreference.System,
    TimeFormatPreference TimeFormat = TimeFormatPreference.Automatic)
{
    internal static string Key(GeneralOption option) => option switch
    {
        GeneralOption.Quota => "MenuDisplayMode",
        GeneralOption.Theme => "PanelTheme",
        GeneralOption.Language => "InterfaceLanguage",
        GeneralOption.Time => "TimeFormat",
        _ => throw new ArgumentOutOfRangeException(nameof(option))
    };

    // AppKit applies Increase Contrast to the base appearance. High-contrast
    // names are for matching only and return nil from appearanceNamed:.
    internal static string? AppearanceName(ThemePreference theme) => theme switch
    {
        ThemePreference.Dark => "NSAppearanceNameDarkAqua",
        ThemePreference.Light => "NSAppearanceNameAqua",
        _ => null
    };

    internal static MacGeneralPreferences Load(Func<string, long> read)
    {
        MacGeneralPreferences result = new();
        // The three source pickers share one validated SourcePreferences value.
        foreach (var option in new[] { GeneralOption.Quota, GeneralOption.Theme, GeneralOption.Language, GeneralOption.Time })
            result = result.With(option, read(Key(option)));
        return result;
    }

    internal (MacGeneralPreferences Preferences, bool IconOnly) MigrateIcon(bool? saved, Action saveIconOnly)
    {
        if (Mode != MenuMode.Icon) return (this, saved == true);
        // Preserve this independently before a pin can replace the legacy mode.
        if (saved == null) saveIconOnly();
        return (this with { Mode = MenuMode.FiveHours }, saved ?? true);
    }

    internal MacGeneralPreferences WithPin(SourcePreferences sources) => this with
    {
        Mode = sources.CodexWindow switch
        {
            DisplayedLimitPreference.FiveHour => MenuMode.FiveHours,
            DisplayedLimitPreference.Weekly => MenuMode.Weekly,
            DisplayedLimitPreference.MostConstrained => MenuMode.Lowest,
            _ => Mode
        }
    };

    internal MacGeneralPreferences With(GeneralOption option, long value)
    {
        if (value is < 0 or > int.MaxValue) return this;
        return option switch
        {
            GeneralOption.Quota when Enum.IsDefined((MenuMode)value) => this with { Mode = (MenuMode)value },
            GeneralOption.Theme when Enum.IsDefined((ThemePreference)value) => this with { Theme = (ThemePreference)value },
            GeneralOption.Language when Enum.IsDefined((LanguagePreference)value) =>
                this with { Language = (LanguagePreference)value },
            GeneralOption.Time when Enum.IsDefined((TimeFormatPreference)value) =>
                this with { TimeFormat = (TimeFormatPreference)value },
            _ => this
        };
    }
}
