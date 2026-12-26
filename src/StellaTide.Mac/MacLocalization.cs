using System.Globalization;
using System.Resources;
using System.Text.Json;
using StellaTide.Infrastructure.Settings;
using StellaTide.Localization;
using StellaTide.Mac.Views;

namespace StellaTide.Mac;

internal static class MacLocalization
{
    private static readonly ResourceManager Chinese = new(
        "StellaTide.Mac.SimplifiedChinese", typeof(MacLocalization).Assembly);

    internal static void Apply(CultureInfo culture, CultureInfo regionalCulture) =>
        Strings.Current.SetCulture(culture, regionalCulture, Chinese);

    internal static CultureInfo DisplayCulture(LanguagePreference preference, string? preferred, CultureInfo fallback)
    {
        var language = LanguagePreferenceResolver.Resolve(preference, SystemCulture(preferred, fallback));
        return CultureInfo.GetCultureInfo(language == LanguagePreference.SimplifiedChinese ? "zh-CN" : "en-US");
    }

    private static CultureInfo SystemCulture(string? identifier, CultureInfo fallback)
    {
        if (string.IsNullOrWhiteSpace(identifier)) return fallback;
        try { return CultureInfo.GetCultureInfo(identifier.Split('@')[0].Replace('_', '-')); }
        catch (CultureNotFoundException) { return fallback; }
    }

    internal static CultureInfo RegionalClock(CultureInfo fallback, string? locale, string? pattern)
    {
        // NSDateFormatter's j template observes the macOS 24-hour override.
        // Use only the hour cycle and period placement, never an ICU format
        // string verbatim in .NET.
        var culture = SystemCulture(locale, fallback);
        if (string.IsNullOrWhiteSpace(pattern)) return culture;
        if (TwelveHour(pattern) is not { } twelve ||
            twelve == TwelveHour(culture.DateTimeFormat.ShortTimePattern)) return culture;
        var result = (CultureInfo)culture.Clone();
        bool leading = pattern.TrimStart().StartsWith('a');
        result.DateTimeFormat.ShortTimePattern = !twelve ? "HH:mm" : leading ? "tt h:mm" : "h:mm tt";
        result.DateTimeFormat.LongTimePattern = !twelve ? "HH:mm:ss" : leading ? "tt h:mm:ss" : "h:mm:ss tt";
        return result;
    }

    private static bool? TwelveHour(string pattern)
    {
        // A format such as the Canadian French HH 'h' mm has a literal h.
        char quote = default;
        for (int i = 0; i < pattern.Length; ++i)
        {
            char ch = pattern[i];
            if (ch == '\\') { ++i; continue; }
            if (quote != default)
            {
                if (ch == quote) quote = default;
                continue;
            }
            if (ch is '\'' or '"') quote = ch;
            if (ch is 'h' or 'K') return true;
            if (ch is 'H' or 'k') return false;
        }
        return null;
    }

    // Exercise the actual panel formatters in the signed app without starting AppKit or Codex.
    internal static int Check(string[] args)
    {
        if (args is not ["--check-localization", "zh-CN" or "en-US"]) return 2;
        Apply(CultureInfo.GetCultureInfo(args[1]), CultureInfo.InvariantCulture);
        var reset = new DateTimeOffset(new DateTime(2030, 1, 5, 21, 34, 0, DateTimeKind.Local));
        var week = QuotaRow.From(new("Weekly limit", 50, 10_080, reset), reset.AddDays(-3.5));
        var today = DateOnly.FromDateTime(reset.DateTime);
        var tokens = TokenHistory.From(new(123, 12, 82_080, 0, 4, [new(today, 12)]), today);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            week.Name, week.Reset, week.Margin,
            Labels = tokens.Metrics.Select(metric => metric.Label),
            Values = tokens.Metrics.Select(metric => metric.Value),
            Today = tokens.Days[^1].Value
        }));
        return 0;
    }
}
