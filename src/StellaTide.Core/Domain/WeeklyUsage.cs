namespace StellaTide.Domain;

internal readonly record struct WeeklyUsage(double UsedPercent, double ReferenceUsedPercent)
{
    private const long WeekTicks = UsageWindow.WeeklyMinutes * TimeSpan.TicksPerMinute;

    internal double ReferenceRemainingPercent => 100d - ReferenceUsedPercent;

    // Round each percentage first so the signed margin matches the displayed comparison.
    internal int RoundedUsedPercent => (int)Math.Round(UsedPercent, MidpointRounding.ToEven);
    internal int RoundedReferenceUsedPercent => (int)Math.Round(ReferenceUsedPercent, MidpointRounding.ToEven);
    internal int Margin => RoundedReferenceUsedPercent - RoundedUsedPercent;

    internal static WeeklyUsage? From(UsageWindow window, DateTimeOffset now)
    {
        if (window.WindowDurationMinutes != UsageWindow.WeeklyMinutes || window.ResetsAt is not { } reset ||
            reset < now || !double.IsFinite(window.UsedPercent))
        {
            return null;
        }

        // Work in whole ticks until the final division so exact half points stay exact.
        var elapsedTicks = Math.Max(0, WeekTicks - (reset - now).Ticks);
        return new(Math.Clamp(window.UsedPercent, 0d, 100d), elapsedTicks * 100d / WeekTicks);
    }
}
