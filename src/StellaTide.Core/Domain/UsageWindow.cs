namespace StellaTide.Domain;

public sealed record UsageWindow(
    string Label,
    double UsedPercent,
    long? WindowDurationMinutes,
    DateTimeOffset? ResetsAt)
{
    internal const long FiveHourMinutes = 5 * 60;
    internal const long WeeklyMinutes = 7 * 24 * 60;

    internal bool WasClamped { get; init; }
    internal bool HasMalformedResetTime { get; init; }
    public double RemainingPercent => Math.Clamp(100d - UsedPercent, 0d, 100d);
}
