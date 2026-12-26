namespace StellaTide.Domain;

public sealed record SpendLimit(
    string Used,
    string Limit,
    double RemainingPercent,
    DateTimeOffset ResetsAt)
{
    internal bool WasClamped { get; init; }
}
