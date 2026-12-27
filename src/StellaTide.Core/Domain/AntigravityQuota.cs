namespace StellaTide.Domain;

internal enum AntigravityGroup { Gemini, ThirdParty }

internal enum AntigravityPeriod { FiveHours, Weekly }

internal sealed record AntigravityBucket(
    string Id,
    AntigravityPeriod Period,
    double? RemainingFraction,
    long? RemainingAmount,
    DateTimeOffset? ResetsAt,
    bool Disabled)
{
    internal bool Available => !Disabled && (RemainingFraction, RemainingAmount) is
        (>= 0 and <= 1, null) or (null, >= 0);
}

internal sealed record AntigravityQuota(
    IReadOnlyList<AntigravityBucket> Gemini,
    IReadOnlyList<AntigravityBucket> ThirdParty)
{
    internal bool HasBuckets => Gemini.Count != 0 || ThirdParty.Count != 0;

    internal IReadOnlyList<AntigravityBucket> GetBuckets(AntigravityGroup group) => group switch
    {
        AntigravityGroup.Gemini => Gemini,
        AntigravityGroup.ThirdParty => ThirdParty,
        _ => []
    };
}
