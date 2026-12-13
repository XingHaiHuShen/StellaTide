using StellaTide.Application.Updates;
using StellaTide.Localization;

namespace StellaTide.Views.ViewModels;

internal enum UpdateAction
{
    Check,
    Cancel,
    Download,
    Restart,
    Manual,
    None
}

internal sealed record UpdateCardViewModel(
    string Title, string Detail, string ButtonText, UpdateAction Action,
    string Notes = "", double? Progress = null, bool ShowManualLink = false)
{
    internal static UpdateCardViewModel Create(UpdateState state, Version installed, string source, bool canInstall)
    {
        var release = state.Release;
        var version = release?.Version;
        var notes = release?.Notes ?? string.Empty;
        var current = Strings.Format("Update_Installed", installed);
        var check = Strings.Get("Update_Check");
        var cancel = Strings.Get("Common_Cancel");
        var retry = Strings.Get("Update_Retry");
        const double mib = 1024 * 1024;
        return state.Phase switch
        {
            UpdatePhase.Checking => new(Strings.Get("Update_Checking"), source, cancel, UpdateAction.Cancel),
            UpdatePhase.Current => new(Strings.Get("Update_Current"), $"{installed} · {source}", check, UpdateAction.Check),
            UpdatePhase.Ahead => new(Strings.Get("Update_Ahead"), $"{installed} · {source} {version}", check, UpdateAction.Check),
            UpdatePhase.Available when !canInstall => new(Strings.Format("Update_Available", version),
                Strings.Get("Update_PortableOnly"), Strings.Get("Update_ReleasePage"), UpdateAction.Manual, notes),
            UpdatePhase.Available => new(Strings.Format("Update_Available", version),
                $"{source} · {release!.Size / mib:N1} MiB", Strings.Get("Update_Download"), UpdateAction.Download, notes),
            UpdatePhase.Downloading => new(Strings.Format("Update_Downloading", version),
                $"{state.Received / mib:N1} / {release!.Size / mib:N1} MiB · {state.Received * 100 / release.Size}%",
                cancel, UpdateAction.Cancel, notes, state.Received * 100d / release.Size),
            UpdatePhase.Ready => new(Strings.Format("Update_Ready", version), Strings.Get("Update_Verified"),
                Strings.Get("Update_Restart"), UpdateAction.Restart, notes),
            UpdatePhase.Installing or UpdatePhase.Restarting => new(Strings.Get("Update_Installing"),
                Strings.Get("Update_MainOnly"), string.Empty, UpdateAction.None, notes),
            UpdatePhase.CheckFailed => new(Strings.Get("Update_CheckFailed"), Strings.Format("Update_SourceError", source),
                retry, UpdateAction.Check, ShowManualLink: true),
            UpdatePhase.DownloadFailed => new(Strings.Get("Update_DownloadFailed"), Strings.Get("Update_DownloadHelp"),
                retry, UpdateAction.Download, notes, ShowManualLink: true),
            UpdatePhase.VerificationFailed => new(Strings.Get("Update_VerificationFailed"), Strings.Get("Update_NotInstalled"),
                check, UpdateAction.Check, ShowManualLink: true),
            UpdatePhase.InstallFailed => new(Strings.Get("Update_InstallFailed"), Strings.Get("Update_InstallHelp"),
                check, UpdateAction.Check, ShowManualLink: true),
            _ => new(current, Strings.Format("Update_Stable", source), check, UpdateAction.Check)
        };
    }
}
