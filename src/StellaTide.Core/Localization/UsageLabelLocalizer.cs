using System.Globalization;
using StellaTide.Domain;

namespace StellaTide.Localization;

public static class UsageLabelLocalizer
{
    internal static string Localize(UsageWindow window, CultureInfo? culture = null)
    {
        culture ??= Strings.Current.Culture;
        return window.WindowDurationMinutes switch
        {
            UsageWindow.WeeklyMinutes => Strings.GetForCulture("Usage_WeeklyLimit", culture),
            > 0 and var m when m % 1440 == 0 => Strings.FormatForCulture(culture, "Usage_DayLimit", m / 1440),
            > 0 and var m when m % 60 == 0 => Strings.FormatForCulture(culture, "Usage_HourLimit", m / 60),
            > 0 and var m => Strings.FormatForCulture(culture, "Usage_MinuteLimit", m),
            _ => Localize(window.Label, culture)
        };
    }

    internal static string Fallback(UsageWindow window, CultureInfo culture) => window.WindowDurationMinutes switch
    {
        UsageWindow.WeeklyMinutes => Strings.GetForCulture("Sources_ShowingWeekly", culture),
        UsageWindow.FiveHourMinutes => Strings.GetForCulture("Sources_ShowingFiveHours", culture),
        _ => Strings.FormatForCulture(culture, "Sources_ShowingOther", Localize(window, culture))
    };

    public static string Localize(string label, CultureInfo? culture = null)
    {
        culture ??= Strings.Current.Culture;
        return label switch
        {
            "Weekly limit" => Strings.GetForCulture("Usage_WeeklyLimit", culture),
            "Primary limit" => Strings.GetForCulture("Usage_PrimaryLimit", culture),
            "Secondary limit" => Strings.GetForCulture("Usage_SecondaryLimit", culture),
            _ when TryReadDuration(label, 'd', out var days) =>
                Strings.FormatForCulture(culture, "Usage_DayLimit", days),
            _ when TryReadDuration(label, 'h', out var hours) =>
                Strings.FormatForCulture(culture, "Usage_HourLimit", hours),
            _ when TryReadDuration(label, 'm', out var minutes) =>
                Strings.FormatForCulture(culture, "Usage_MinuteLimit", minutes),
            _ => label
        };
    }

    private static bool TryReadDuration(string label, char unit, out long value)
    {
        value = 0;
        var suffix = $"{unit} limit";
        return label.EndsWith(suffix, StringComparison.Ordinal) &&
            long.TryParse(
                label.AsSpan(0, label.Length - suffix.Length),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out value);
    }
}
