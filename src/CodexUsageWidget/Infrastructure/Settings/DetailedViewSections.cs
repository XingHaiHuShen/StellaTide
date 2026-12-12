namespace CodexUsageWidget.Infrastructure.Settings;

[Flags]
public enum DetailedViewSections
{
    None = 0,
    Overview = 1,
    CreditsAndLimits = 2,
    TokenActivity = 4,
    All = Overview | CreditsAndLimits | TokenActivity
}
