using StellaTide.Domain;

namespace StellaTide.Views.ViewModels;

public sealed record RateLimitResetSummaryViewModel(
    string AvailableText,
    string? ToolTipText,
    IReadOnlyList<RateLimitResetCreditViewModel> Credits)
{
    public bool HasSelectableCredits => Credits.Count > 0;
}

public sealed record RateLimitResetCreditViewModel(
    string? CreditId,
    DateTimeOffset? ExpiresAt,
    string ExpirationText,
    string UseButtonText)
{
    // Preserve the identity of the displayed row while a new reading is queued.
    internal string? AccountKey { get; init; }
    internal RateLimitResetCredit? SelectedCredit { get; init; }
}
