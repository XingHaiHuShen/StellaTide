using System.ComponentModel;
using System.Windows;
using StellaTide.Application;
using StellaTide.Localization;
using StellaTide.Views.Controls;
using StellaTide.Views.ViewModels;
using Binding = System.Windows.Data.Binding;

namespace StellaTide.Views;

internal sealed class RateLimitResetController : INotifyPropertyChanged
{
    private readonly RateLimitResetUseCase _resetUseCase;
    private readonly Func<TimeFormatPreference> _getTimeFormat;

    public RateLimitResetController(RateLimitResetUseCase resetUseCase, Func<TimeFormatPreference> getTimeFormat)
    {
        _resetUseCase = resetUseCase;
        _getTimeFormat = getTimeFormat;
        _resetUseCase.AvailabilityChanged += () =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanUseReset)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsDialogOpen { get; private set; }

    public bool CanUseReset => !_resetUseCase.IsBusy;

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
            Window.GetWindow(section) is not { } owner)
        {
            return;
        }

        _ = UseResetAsync(owner, e.Credit);
    }

    private bool Confirm(Window owner, RateLimitResetCreditViewModel credit)
    {
        IsDialogOpen = true;
        try
        {
            var confirmation = new RateLimitResetConfirmationWindow(credit, _getTimeFormat()) { Owner = owner };
            return confirmation.ShowDialog() == true;
        }
        finally
        {
            IsDialogOpen = false;
        }
    }

    private async Task UseResetAsync(Window owner, RateLimitResetCreditViewModel credit)
    {
        try
        {
            var result = await _resetUseCase.TryUseAsync(
                credit.CreditId, _ => Task.FromResult(Confirm(owner, credit)),
                new ResetContext(credit.AccountKey) { SelectedCredit = credit.SelectedCredit }, CancellationToken.None);
            if (result is null)
            {
                return;
            }
            var message = result.Status switch
            {
                RateLimitResetUseStatus.NothingToReset => Strings.Get("Usage_ResetNothingToReset"),
                RateLimitResetUseStatus.NoCredit => Strings.Get("Usage_ResetNoCredit"),
                RateLimitResetUseStatus.AccountUnverified => Strings.Get("Usage_ResetAccountUnverified"),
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
        }
    }
}
