namespace CodexUsageWidget.Domain;

public sealed record DailyTokenUsage(
    DateOnly Date,
    long Tokens)
{
    public TokenUsageSource Source { get; init; }
}

public enum TokenUsageSource
{
    Account,
    Local
}
