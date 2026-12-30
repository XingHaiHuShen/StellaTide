using StellaTide.Application;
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
    internal UpdateChannelViewModel? Channels { get; init; }
    internal Version? ReleaseVersion { get; init; }
    internal bool ShowRecheck => Action is UpdateAction.Download or UpdateAction.Manual;

    internal static UpdateCardViewModel Create(UpdateState state, Version installed, string source, bool canInstall,
        TimeFormatPreference timeFormat = TimeFormatPreference.Automatic)
    {
        var channels = UpdateChannelViewModel.Create(state, timeFormat);
        if (channels is not null) source = channels.ActiveSource;
        return CreateCard(state, installed, source, canInstall, timeFormat) with
        {
            Channels = channels,
            ReleaseVersion = state.Release?.Version
        };
    }

    private static UpdateCardViewModel CreateCard(UpdateState state, Version installed, string source, bool canInstall,
        TimeFormatPreference timeFormat)
    {
        var release = state.Release;
        var version = release?.Version;
        var notes = (Strings.Current.Culture.TwoLetterISOLanguageName == "zh"
            ? release?.ChineseNotes : release?.EnglishNotes) ?? string.Empty;
        var current = Strings.Format("Update_Installed", installed);
        var check = Strings.Get("Update_Check");
        var cancel = Strings.Get("Common_Cancel");
        var retry = Strings.Get("Update_Retry");
        const double mib = 1024 * 1024;
        return state.Phase switch
        {
            UpdatePhase.Checking => new(Strings.Get("Update_Checking"), source, cancel, UpdateAction.Cancel),
            UpdatePhase.VerifyingToken => new(Strings.Get("Update_VerifyingToken"), Strings.Get("Update_Personal"),
                cancel, UpdateAction.Cancel),
            UpdatePhase.Current => new(Strings.Get("Update_Current"), $"{installed} · {source}", check, UpdateAction.Check),
            UpdatePhase.Ahead => new(Strings.Get("Update_Ahead"), $"{installed} · {source} {version}", check, UpdateAction.Check),
            UpdatePhase.Available when !canInstall => new(Strings.Format("Update_Available", version),
                Strings.Get("Update_PortableOnly"), Strings.Get("Update_ReleasePage"), UpdateAction.Manual, notes),
            UpdatePhase.Available => new(Strings.Format("Update_Available", version),
                $"{source} · {release!.Size / mib:N1} MiB", Strings.Get("Update_Download"), UpdateAction.Download, notes),
            UpdatePhase.Downloading => new(Strings.Format("Update_Downloading", version),
                $"{state.Received / mib:N1} / {release!.Size / mib:N1} MiB · {state.Received * 100 / release.Size}%",
                cancel, UpdateAction.Cancel, notes, state.Received * 100d / release.Size),
            UpdatePhase.Ready => new(Strings.Format("Update_Ready", version),
                Strings.Get(state.BlockedBy switch
                {
                    UpdateBlocker.Diagnostics => "Update_CloseDiagnostics",
                    UpdateBlocker.FileInUse => "Update_FileInUse",
                    _ => "Update_Verified"
                }),
                Strings.Get("Update_Restart"), UpdateAction.Restart, notes),
            UpdatePhase.Installing or UpdatePhase.Restarting => new(Strings.Get("Update_Installing"),
                Strings.Get("Update_MainOnly"), string.Empty, UpdateAction.None, notes),
            UpdatePhase.CheckFailed => new(Strings.Get("Update_CheckFailed"),
                UpdateChannelViewModel.DescribeProblem(state.Problem, source, timeFormat),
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
