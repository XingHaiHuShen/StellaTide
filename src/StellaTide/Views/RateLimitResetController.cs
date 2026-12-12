using System.ComponentModel;
using System.Windows;
using StellaTide.Application;
using StellaTide.Localization;
using StellaTide.Views.Controls;
using StellaTide.Views.ViewModels;
using Binding = System.Windows.Data.Binding;

namespace StellaTide.Views;

internal sealed class RateLimitResetController(
    RateLimitResetUseCase resetUseCase,
    Func<TimeFormatPreference> getTimeFormat) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsDialogOpen { get; private set; }

    public bool CanUseReset { get; private set; } = true;

    public DetailedCreditsAndLimitsSection CreateView()
    {
        var section = new DetailedCreditsAndLimitsSection();
        // A replacement view observes an in-flight reset without retaining the previous view.
        section.BindResetAvailability(new Binding(nameof(CanUseReset)) { Source = this });
        section.ResetUseRequested += OnResetUseRequested;
        return section;
    }

    private void OnResetUseRequested(object? sender, RateLimitResetRequestedEventArgs e)
    {
        if (!CanUseReset || IsDialogOpen || sender is not DetailedCreditsAndLimitsSection section ||
            Window.GetWindow(section) is not { } owner || !Confirm(owner, e.Credit))
        {
            return;
        }

        _ = UseResetAsync(owner, e.Credit.CreditId);
    }

    private bool Confirm(Window owner, RateLimitResetCreditViewModel credit)
    {
        IsDialogOpen = true;
        try
        {
            var confirmation = new RateLimitResetConfirmationWindow(credit, getTimeFormat()) { Owner = owner };
            return confirmation.ShowDialog() == true;
        }
        finally
        {
            IsDialogOpen = false;
        }
    }

    private async Task UseResetAsync(Window owner, string? creditId)
    {
        SetAvailability(false);
        try
        {
            var result = await resetUseCase.UseAsync(creditId);
            var message = result.Status switch
            {
                RateLimitResetUseStatus.NothingToReset => Strings.Get("Usage_ResetNothingToReset"),
                RateLimitResetUseStatus.NoCredit => Strings.Get("Usage_ResetNoCredit"),
                RateLimitResetUseStatus.TimedOut => Strings.Get("Error_ResponseTimeout"),
                RateLimitResetUseStatus.Failed => Strings.Format("Usage_ResetFailure", result.ErrorMessage ?? string.Empty),
                _ => null
            };
            if (message is not null && owner.IsLoaded)
            {
                IsDialogOpen = true;
                System.Windows.MessageBox.Show(
                    owner,
                    message,
                    Strings.Get("Usage_RateLimitResets"),
                    MessageBoxButton.OK,
                    result.Status == RateLimitResetUseStatus.NothingToReset
                        ? MessageBoxImage.Information
                        : MessageBoxImage.Warning);
            }
        }
        finally
        {
            IsDialogOpen = false;
            SetAvailability(true);
        }
    }

    private void SetAvailability(bool enabled)
    {
        CanUseReset = enabled;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanUseReset)));
    }
}
