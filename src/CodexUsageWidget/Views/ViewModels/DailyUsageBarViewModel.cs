namespace CodexUsageWidget.Views.ViewModels;

public sealed record DailyUsageBarViewModel(
    double Height,
    string DateText,
    string TokensText,
    string? SourceText,
    string? PeakComparisonText)
{
    public bool HasUsage => SourceText is not null;
}
