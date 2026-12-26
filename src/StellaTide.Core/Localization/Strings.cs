using System.ComponentModel;
using System.Globalization;
using System.Resources;

namespace StellaTide.Localization;

public sealed class Strings : INotifyPropertyChanged
{
    private static readonly ResourceManager ResourceManager = new(
        "StellaTide.Resources.Strings",
        typeof(Strings).Assembly);
    private ResourceManager? _embeddedChinese;
    private CultureInfo _culture = CultureInfo.GetCultureInfo("en-US");
    private CultureInfo _windowsRegionalCulture = CultureInfo.CurrentCulture;

    private Strings()
    {
    }

    public static Strings Current { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public string this[string key] => Get(key);

    public CultureInfo Culture => _culture;

    public CultureInfo WindowsRegionalCulture => _windowsRegionalCulture;

    public static string Get(string key) => GetForCulture(key, Current._culture);

    public static string GetForCulture(string key, CultureInfo culture)
    {
        if (Current._embeddedChinese is { } chinese && culture.TwoLetterISOLanguageName == "zh" &&
            chinese.GetString(key, CultureInfo.InvariantCulture) is { } value)
            return value;
        return ResourceManager.GetString(key, culture) ?? key;
    }

    public static string Format(string key, params object?[] arguments) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), arguments);

    public static string FormatForCulture(
        CultureInfo culture,
        string key,
        params object?[] arguments) =>
        string.Format(culture, GetForCulture(key, culture), arguments);

    public void SetCulture(
        CultureInfo culture,
        CultureInfo? windowsRegionalCulture = null) =>
        SetCulture(culture, windowsRegionalCulture, embeddedChinese: null);

    internal void SetCulture(CultureInfo culture, CultureInfo? windowsRegionalCulture, ResourceManager? embeddedChinese)
    {
        ArgumentNullException.ThrowIfNull(culture);
        _embeddedChinese = embeddedChinese;
        if (windowsRegionalCulture is not null)
        {
            _windowsRegionalCulture = windowsRegionalCulture;
        }

        var changed = !string.Equals(
            _culture.Name,
            culture.Name,
            StringComparison.OrdinalIgnoreCase);
        _culture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        if (changed)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        }
    }
}
