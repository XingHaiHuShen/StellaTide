using StellaTide.Application;
using StellaTide.Application.Updates;
using StellaTide.Localization;

namespace StellaTide.Views.ViewModels;

internal sealed record UpdateChannelViewModel(UpdateAccess Access, UpdatePhase Phase, string Warning,
    string Quota, TimeFormatPreference TimeFormat)
{
    internal string ActiveSource => Strings.Get(Access.Effective == UpdateChannel.GitHubPersonal
        ? "Update_Personal" : "Update_Anonymous");
    internal bool Busy => Phase is UpdatePhase.Checking or UpdatePhase.VerifyingToken or
        UpdatePhase.Downloading or UpdatePhase.Installing or UpdatePhase.Restarting;
    internal bool CanChange => !Busy && Phase != UpdatePhase.Ready;

    internal static UpdateChannelViewModel? Create(UpdateState state, TimeFormatPreference timeFormat)
    {
        if (state.Access is not { } access) return null;
        var warning = access.Fallback switch
        {
            UpdateQueryFailure.InvalidToken => Strings.Get("Update_InvalidFallback"),
            UpdateQueryFailure.Unreadable => Strings.Get("Update_UnreadableFallback"),
            UpdateQueryFailure.Unverified => Strings.Get("Update_UnverifiedFallback"),
            _ => string.Empty
        };
        var quota = access.Effective == UpdateChannel.GitHubPersonal && state.Release?.Quota is { } q
            ? Strings.Format("Update_PersonalQuota", q.Remaining, q.Limit) : string.Empty;
        return new(access, state.Phase, warning, quota, timeFormat);
    }

    internal string VerificationError(UpdateProblem problem)
    {
        var message = DescribeProblem(problem, Strings.Get("Update_Personal"), TimeFormat);
        return Access.HasToken ? Strings.Format("Update_KeptToken", message) : message;
    }

    internal static string DescribeProblem(UpdateProblem? problem, string source, TimeFormatPreference timeFormat) =>
        problem?.Failure switch
        {
            UpdateQueryFailure.RateLimited when problem.RetryAt is { } retryAt =>
                Strings.Format("Update_LimitedUntil", source, TimeTextFormatter.FormatTimeWithSeconds(
                    retryAt.ToLocalTime(), timeFormat)),
            UpdateQueryFailure.RateLimited => Strings.Format("Update_Limited", source),
            UpdateQueryFailure.Denied => Strings.Format("Update_Denied", source),
            UpdateQueryFailure.InvalidToken => Strings.Get("Update_TokenInvalid"),
            UpdateQueryFailure.Unverified => Strings.Get("Update_TokenUnverified"),
            UpdateQueryFailure.SaveFailed => Strings.Get("Update_TokenSaveFailed"),
            UpdateQueryFailure.Busy => Strings.Get("Update_Busy"),
            _ => Strings.Format("Update_SourceError", source)
        };
}
