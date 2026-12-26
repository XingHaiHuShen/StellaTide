namespace StellaTide.Domain;

public sealed record UsageWindow(
    string Label,
    double UsedPercent,
    long? WindowDurationMinutes,
    DateTimeOffset? ResetsAt)
{
    internal bool WasClamped { get; init; }
    internal bool HasMalformedResetTime { get; init; }
    public double RemainingPercent => Math.Clamp(100d - UsedPercent, 0d, 100d);
}
