using StellaTide.Application;
using StellaTide.Application.Updates;
using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Views;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac;

internal sealed partial class MenuApplication
{
    private sealed record ResetDialog(ResetPrompt Prompt, AutoResetState? Automatic = null,
        TaskCompletionSource<bool>? Response = null, CreditPages? Pages = null);

    private ResetDialog? _resetDialog;

    private async Task<InstallResult> InstallUpdateAsync(UpdateRelease release, string zip, CancellationToken token)
    {
        await _stoppingCodex.WaitAsync(token).ConfigureAwait(false);
        if (_codex?.Resets is not { } resets)
            return await MacUpdateInstaller.InstallAsync(release, zip, token, () => false).ConfigureAwait(false);
        return await resets.DuringUpdateAsync(transfer => MacUpdateInstaller.InstallAsync(release, zip, token, () =>
        {
            transfer();
            return resets.GrantWarningPending;
        })).ConfigureAwait(false);
    }

    private static void ShowGrantWarning() =>
        Dialogs.Alert(Text("自动用卡授权未保存", "Automatic reset permission not saved"),
            Text("请检查本机目录权限，为需要的账号重新开启自动用卡。",
                "Check folder permissions and re-enable automatic resets for the affected accounts."),
            Text("好", "OK"));

    private void HandleReset(nint sender)
    {
        if (_relaunch is not null || _updates.State.HandingOff || _resetDialog is not null ||
            _codex?.Resets.Current is not { } controller || _panel?.ResetControl(sender) is not { } control) return;
        if (_page == Page.Usage && control.AutoReset is { } observed)
        {
            // NSButton optimistically toggles itself before invoking the target.
            Send(sender, "setState:", observed.Enabled ? 1 : 0);
            if (observed.Enabled)
            {
                if (!controller.SetAutomatic(false, observed))
                    OnMainThread(_target, "resetRevocationFailed:");
                Render(focus: Command.ToggleAutoReset);
            }
            else
            {
                _resetDialog = new(ResetText.Enable, observed);
                _panel.Close();
            }
        }
        else if (_page == Page.Credits && control.ResetChoice is { } choice &&
            CurrentReading is { Refreshing: false, Failed: false } reading && ReferenceEquals(reading.Snapshot, choice.Source))
        {
            _ = RequestManualAsync(controller, choice);
        }
    }

    private async Task RequestManualAsync(MacResetController controller, ManualResetChoice choice)
    {
        // Reserve the manual slot immediately, including the time AppKit
        // needs to dismiss the popover before presenting the modal alert.
        var status = await controller.UseAsync(choice, token =>
        {
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _resetDialog = new(ResetText.Manual(choice, DateTimeOffset.Now, _general.TimeFormat), Response: answer, Pages: _creditPages);
            _panel!.Close();
            return answer.Task.WaitAsync(token);
        }).ConfigureAwait(false);
        if (status == RateLimitResetUseStatus.AccountUnverified &&
            !ReferenceEquals(choice.Generation, _codex?.Monitor.AccountGeneration) && !_stopping)
            OnMainThread(_target, "resetInvalidated:");
    }

    private void ResetAccountWarning(bool revoking)
    {
        _panel?.Close();
        string message = revoking
            ? Text("未能确认已关闭原账号的自动用卡。请切回原账号核对开关和目录权限。",
                "Could not confirm that automatic resets were turned off. Return to the original account and check the setting and folder permissions.")
            : Text("账号状态已变化，本次重置未发送。请刷新后重新确认。",
                "Account status changed. No reset was sent. Refresh and confirm again.");
        Dialogs.Alert(Text("请核对 Codex 账号", "Check your Codex account"), message, Text("好", "OK"));
    }

    private void ConfirmReset()
    {
        if (_resetDialog is not { } dialog) return;
        try
        {
            if (_relaunch is not null || _updates.State.HandingOff || _codex?.Resets.Current is not { } controller) return;
            Send(_application, "activate");
            bool accepted = Dialogs.ConfirmReset(dialog.Prompt) && !_stopping;
            if (dialog.Automatic is { } observed)
            {
                if (accepted && !controller.SetAutomatic(true, observed))
                    Dialogs.Alert(Text("未开启自动用卡", "Automatic resets still off"),
                        Text("请刷新额度，检查账号和用卡记录权限。", "Refresh quota and check the account and reset folder permissions."),
                        Text("好", "OK"));
            }
            else dialog.Response?.TrySetResult(accepted);
        }
        finally
        {
            dialog.Response?.TrySetResult(false);
            _resetDialog = null;
        }
        if (!_stopping && _panel?.IsVisible == false && Get(_button, "window") != 0)
        {
            _page = dialog.Automatic is null ? Page.Credits : Page.Usage;
            _creditPages = dialog.Pages;
            Toggle();
        }
    }
}
