using System.Windows.Media;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;

namespace StellaTide.Views.ViewModels;

public sealed class UsageLimitViewModel
{
    private readonly TimeFormatPreference _timeFormatPreference;

    public UsageLimitViewModel(
        string label,
        UsageWindow window,
        TimeFormatPreference timeFormatPreference = TimeFormatPreference.Automatic,
        bool includeWeeklyReference = false,
        DateTimeOffset? now = null)
    {
        Label = label;
        PinWindow = window.WindowDurationMinutes switch
        {
            300 => DisplayedLimitPreference.FiveHour,
            >= 10_000 => DisplayedLimitPreference.Weekly,
            _ => null
        };
        UsedPercent = window.UsedPercent;
        IsNormal = window.RemainingPercent > 25;
        UsedText = Strings.Format("Usage_UsedPercent", Math.Round(window.UsedPercent));
        RemainingText = Strings.Format(
            "Usage_RemainingPercent",
            Math.Round(window.RemainingPercent));
        _timeFormatPreference = timeFormatPreference;
        ResetsAt = window.ResetsAt;
        var currentTime = now ?? DateTimeOffset.Now;
        ResetText = FormatResetText(currentTime, preciseCountdown: false);
        ProgressBrush = CreateProgressBrush(window.RemainingPercent);

        if (includeWeeklyReference && WeeklyUsage.From(window, currentTime) is { } weekly)
        {
            var reference = weekly.ReferenceUsedPercent;
            var used = weekly.UsedPercent;
            ReferencePercent = reference;
            WeeklyMarginText = Strings.Format("Usage_WeeklyMargin", weekly.Margin);
            WeeklyComparisonText = Strings.Format("Usage_WeeklyComparison",
                weekly.RoundedUsedPercent, weekly.RoundedReferenceUsedPercent);
            GapLeading = new System.Windows.GridLength(
                Math.Min(used, reference), System.Windows.GridUnitType.Star);
            GapWidth = new System.Windows.GridLength(
                Math.Abs(used - reference), System.Windows.GridUnitType.Star);
            GapTrailing = new System.Windows.GridLength(
                100d - Math.Max(used, reference), System.Windows.GridUnitType.Star);
        }
    }

    public string Label { get; }

    internal DisplayedLimitPreference? PinWindow { get; }

    public double UsedPercent { get; }

    public bool IsNormal { get; }

    public string UsedText { get; }

    public string RemainingText { get; }

    public string ResetText { get; }

    public DateTimeOffset? ResetsAt { get; }

    public double? ReferencePercent { get; }

    public bool HasReference => ReferencePercent.HasValue;

    public string? WeeklyMarginText { get; }

    public string? WeeklyComparisonText { get; }

    public System.Windows.GridLength GapLeading { get; }

    public System.Windows.GridLength GapWidth { get; }

    public System.Windows.GridLength GapTrailing { get; }

    public System.Windows.Media.Brush ProgressBrush { get; }

    internal static SolidColorBrush CreateProgressBrush(double remainingPercent) =>
        new((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(
            UsageTextFormatter.ColorForRemaining(remainingPercent)));

    internal string FormatResetText(DateTimeOffset now, bool preciseCountdown) =>
        ResetsAt is { } reset
            ? UsageTextFormatter.FormatReset(reset, now, _timeFormatPreference, preciseCountdown)
            : Strings.Get("Usage_ResetUnavailable");
}
