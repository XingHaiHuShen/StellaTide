using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Windows;
using StellaTide.Localization;
using StellaTide.Views.ViewModels;

namespace StellaTide.Views.Controls;

public partial class SettingsView
{
    private UpdateChannelViewModel? _channels;
    private UpdateProblem? _tokenProblem;
    private bool _settingUpPersonal;
    private bool _replacingToken;
    private bool _tokenRemoved;
    private bool _submitting;

    internal event Func<UpdateChannel, bool>? UpdateChannelChanged;
    internal event Func<string, Task<UpdateProblem?>>? UpdateTokenSubmitted;
    internal event Func<bool>? UpdateTokenRemoved;

    internal void ClearUpdateToken()
    {
        UpdateToken.Clear();
        _tokenProblem = null;
        SetMessage(TokenValidationError, string.Empty);
    }

    private void ShowUpdateChannels(UpdateChannelViewModel? channels)
    {
        _channels = channels;
        UpdateChannels.Visibility = channels is null ? Visibility.Collapsed : Visibility.Visible;
        if (channels is null)
        {
            ClearUpdateToken();
            return;
        }

        var access = channels.Access;
        if (channels.Phase is UpdatePhase.Downloading or UpdatePhase.Ready or UpdatePhase.Installing)
        {
            _settingUpPersonal = _replacingToken = false;
        }
        if (access.Preferred == UpdateChannel.GitHubPersonal) _settingUpPersonal = false;
        var personal = _settingUpPersonal || access.Preferred == UpdateChannel.GitHubPersonal;
        var busy = channels.Busy || _submitting;
        var editable = channels.Phase != UpdatePhase.Ready;
        var editing = personal && editable && (!access.HasToken || _replacingToken || access.Fallback is not null);
        var previous = _suppressChangeEvents;
        _suppressChangeEvents = true;
        UpdateChannelPicker.SelectedItem = personal ? PersonalUpdateOption : AnonymousUpdateOption;
        _suppressChangeEvents = previous;
        UpdateChannelPicker.IsEnabled = !busy && editable;
        UpdateChannelPicker.Opacity = UpdateChannelPicker.IsEnabled ? 1 : 0.65;
        UpdateTokenPanel.Visibility = personal || access.HasToken || _tokenRemoved ? Visibility.Visible : Visibility.Collapsed;
        UpdateTokenPanel.IsEnabled = !busy;
        EditTokenLink.Visibility = personal && editable && access.HasToken && access.Fallback is null
            ? Visibility.Visible : Visibility.Collapsed;
        EditTokenText.Text = Strings.Get(_replacingToken ? "Common_Cancel" : "Update_ReplaceToken");
        RemoveTokenLink.Visibility = access.HasToken ? Visibility.Visible : Visibility.Collapsed;
        VerifiedTokenDot.Visibility = access.Effective == UpdateChannel.GitHubPersonal && access.Verified && !editing
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateTokenStatus.Text = Strings.Get(editing
            ? access.HasToken ? "Update_ReplaceTokenTitle" : "Update_TokenSetup"
            : !access.HasToken ? "Update_TokenRemoved"
            : !personal ? "Update_TokenRetained"
            : access.Verified ? "Update_TokenVerified" : "Update_TokenSaved");
        UpdateTokenEditor.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        if (!editing) ClearUpdateToken();
        SetMessage(UpdateChannelWarning, channels.Warning);
        SetMessage(UpdateTokenQuota, editing ? string.Empty : channels.Quota);
        SetMessage(TokenValidationError, _tokenProblem is null ? string.Empty : channels.VerificationError(_tokenProblem));
    }

    private static void SetMessage(TextBlock label, string text)
    {
        label.Text = text;
        label.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateChannelPicker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressChangeEvents || _channels is not { CanChange: true } model) return;
        var channel = UpdateChannelPicker.SelectedItem == PersonalUpdateOption
            ? UpdateChannel.GitHubPersonal : UpdateChannel.GitHubAnonymous;
        ClearUpdateToken();
        _tokenRemoved = false;
        _replacingToken = false;
        // First-time setup is a local editing choice. The active channel stays
        // anonymous until the candidate is verified and safely saved.
        _settingUpPersonal = channel == UpdateChannel.GitHubPersonal && !model.Access.HasToken;
        if (_settingUpPersonal || channel == model.Access.Preferred)
        {
            ShowUpdateChannels(model);
            if (_settingUpPersonal) RevealEditor();
        }
        else if (UpdateChannelChanged?.Invoke(channel) != true)
        {
            ShowUpdateChannels(model);
            SetMessage(UpdateChannelWarning, Strings.Get("Update_ChannelSaveFailed"));
        }
    }

    private void EditToken_OnClick(object sender, RoutedEventArgs e)
    {
        ClearUpdateToken();
        _replacingToken = !_replacingToken;
        ShowUpdateChannels(_channels);
        if (_replacingToken) RevealEditor();
    }

    private void RevealEditor()
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (!UpdateTokenEditor.IsVisible || !UpdateToken.IsEnabled) return;
            UpdateToken.Focus();
            UpdateCard.BringIntoView();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void RemoveToken_OnClick(object sender, RoutedEventArgs e)
    {
        ClearUpdateToken();
        if (UpdateTokenRemoved?.Invoke() != true)
        {
            SetMessage(UpdateChannelWarning, Strings.Get("Update_RemoveFailed"));
            return;
        }
        _settingUpPersonal = _replacingToken = false;
        _tokenRemoved = true;
    }

    private void CreateToken_OnClick(object sender, RoutedEventArgs e) =>
        CheckLinkOpened(GitHubReleaseLauncher.TryCreateToken());

    private void UpdateToken_OnChanged(object sender, RoutedEventArgs e)
    {
        using var password = UpdateToken.SecurePassword;
        VerifyTokenButton.IsEnabled = password.Length > 0;
        _tokenProblem = null;
        SetMessage(TokenValidationError, string.Empty);
    }

    private void UpdateToken_OnUnloaded(object sender, RoutedEventArgs e) => ClearUpdateToken();

    private void UpdateToken_OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        VerifyToken_OnClick(sender, e);
    }

    private async void VerifyToken_OnClick(object sender, RoutedEventArgs e)
    {
        if (_submitting || !VerifyTokenButton.IsEnabled || _channels?.CanChange != true ||
            UpdateTokenSubmitted is not { } submit) return;
        _submitting = true;
        var verification = submit(UpdateToken.Password);
        ClearUpdateToken();
        UpdateTokenPanel.IsEnabled = false;
        var problem = await verification;
        _submitting = false;
        if (problem is null)
        {
            _settingUpPersonal = _replacingToken = _tokenRemoved = false;
        }
        else if (problem.Failure != UpdateQueryFailure.Cancelled)
        {
            _tokenProblem = problem;
        }
        ShowUpdateChannels(_channels);
        if (_tokenProblem is not null) RevealEditor();
    }
}
