using StellaTide.Views.ViewModels;

namespace StellaTide.Views.Controls;

public sealed class RateLimitResetRequestedEventArgs(
    RateLimitResetCreditViewModel credit) : EventArgs
{
    public RateLimitResetCreditViewModel Credit { get; } = credit;
}
