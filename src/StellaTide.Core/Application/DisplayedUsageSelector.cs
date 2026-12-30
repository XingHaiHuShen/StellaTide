using StellaTide.Domain;

namespace StellaTide.Application;

internal readonly record struct DisplayedUsage(
    DisplayedLimitPreference Preferred, DisplayedLimitPreference Effective, UsageWindow? Window,
    bool HasFiveHour, bool HasWeekly, int WindowCount)
{
    internal bool IsFallback => Window is not null && Preferred != Effective;
}

public static class DisplayedUsageSelector
{
    internal static DisplayedLimitPreference? FixedPreference(UsageWindow window) =>
        window.WindowDurationMinutes switch
        {
            UsageWindow.FiveHourMinutes => DisplayedLimitPreference.FiveHour,
            UsageWindow.WeeklyMinutes => DisplayedLimitPreference.Weekly,
            _ => null
        };

    // A temporary choice belongs to this reading only. Keep the original
    // preference so the next account or refresh can restore it.
    internal static DisplayedUsage Resolve(UsageSnapshot? snapshot, DisplayedLimitPreference preference)
    {
        if (snapshot is null) return new(preference, preference, null, false, false, 0);
        var windows = snapshot.GeneralWindows;
        var five = windows.FirstOrDefault(w => w.WindowDurationMinutes == UsageWindow.FiveHourMinutes);
        var week = windows.FirstOrDefault(w => w.WindowDurationMinutes == UsageWindow.WeeklyMinutes);
        var preferred = preference switch
        {
            DisplayedLimitPreference.MostConstrained => null,
            DisplayedLimitPreference.Weekly => week ?? five,
            _ => five ?? week
        };
        var selected = preferred ?? UsageSnapshot.MostConstrained(windows);
        var effective = selected is null || preference == DisplayedLimitPreference.MostConstrained
            ? preference : FixedPreference(selected) ?? DisplayedLimitPreference.MostConstrained;
        return new(preference, effective, selected, five != null, week != null, windows.Count);
    }

    public static DisplayedLimitPreference ResolvePreference(
        UsageSnapshot snapshot, DisplayedLimitPreference preference) => Resolve(snapshot, preference).Effective;

    public static bool IsAvailable(UsageSnapshot snapshot, DisplayedLimitPreference preference) =>
        snapshot.GeneralWindows.Any(w => preference == DisplayedLimitPreference.MostConstrained ||
            FixedPreference(w) == preference);

    public static UsageWindow? Select(
        UsageSnapshot snapshot, DisplayedLimitPreference preference) => Resolve(snapshot, preference).Window;
}
