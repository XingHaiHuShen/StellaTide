using StellaTide.Application;
using StellaTide.Domain;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal sealed record ResetPrompt(string Title, string Explanation, string Confirm)
{
    internal static string Cancel => Localize("Common_Cancel");
}

internal static class ResetText
{
    internal static ResetPrompt Enable => new(
        Text("为当前账号开启临期自动重置？", "Enable automatic resets for this account?"),
        Text("仅在重置卡到期前最后 60 秒，通用额度已有消耗时使用。\n\n请先在其他设备关闭自动用卡。星汐无法检测其他设备的开关。\n\n此授权保存在本机。正常退出或更新后保留，异常退出后请重新开启。",
            "StellaTide will use a reset only in its last 60 seconds, when general quota has been used.\n\nTurn off automatic resets on your other devices first. StellaTide cannot check them.\n\nThis permission stays on this Mac after a normal quit or update. Enable it again after an unexpected exit."),
        Text("开启", "Enable"));

    internal static ResetPrompt Manual(ManualResetChoice choice, DateTimeOffset now,
        TimeFormatPreference timeFormat = TimeFormatPreference.Automatic)
    {
        string which = choice.Credit is null
            ? Text("Codex 将选择一张卡，可能不是最早到期的那张。", "Codex will choose a reset. It may expire later than other available resets.")
            : choice.Credit.ExpiresAt is { } end
                ? Text($"第 {choice.Number} 张，{CreditPanel.DateAndTime(end, now, timeFormat)} 到期。",
                    $"Reset #{choice.Number} expires {CreditPanel.DateAndTime(end, now, timeFormat)}.")
                : Text($"第 {choice.Number} 张，长期有效。", $"Reset #{choice.Number} never expires.");
        string description = choice.RetryPending
            ? Text("上次结果未确认。将用原请求编号重试，若上次未成功，这次可能消耗一次重置。",
                "The previous result is unknown. Retrying uses the same request ID and may spend a reset if the first attempt failed.")
            : Text("将为当前账号消耗一次重置，使用后无法撤销。", "This uses one reset on the current account. It cannot be undone.");
        var windows = choice.Source.GeneralWindows.Take(2).Select(window =>
            $"{QuotaRow.NameFor(window)} · {Text("剩余", "remaining")} {QuotaRow.FormatPercent(window.RemainingPercent)}");
        return new(choice.RetryPending ? Text("重试上次重置？", "Retry the previous reset?")
                : Text("现在重置额度？", "Reset quota now?"),
            string.Join("\n", new[] { which, "", description, "" }.Concat(windows)).TrimEnd(),
            choice.RetryPending ? Text("重试", "Retry") : Text("使用一次重置", "Use reset"));
    }

    internal static string? Status(MacResetState state, ResetAvailability? resets, bool refreshing, bool expired)
    {
        if (state.StorageError) return state.ManualResult is RateLimitResetUseStatus.Failed or RateLimitResetUseStatus.TimedOut
            ? Text("记录保存失败，请在 Codex 核对用卡结果。", "Record unavailable. Check the result in Codex.")
            : Text("用卡记录不可用，请检查本机权限。", "Check permissions for local reset records.");
        if (state.Busy) return Text("正在核对重置请求…", "Checking reset request…");
        if (state.Pending) return state.CanRetry && !expired && !refreshing
            ? Text("上次结果待确认，请刷新或重试原请求。", "Result unknown. Refresh or retry the same reset.")
            : Text("结果待确认，请刷新或在 Codex 核对。", "Result unknown. Refresh or check Codex.");
        if (state.ManualResult is { } result) return Result(result);
        if (resets is not { Count: > 0 } || refreshing || expired) return null;
        if (state.Automatic is null) return Text("仅供查看，请检查其他星汐实例或目录权限。", "Read only. Check other instances or permissions.");
        if (!state.Ready) return Text("无法核实账号，请刷新或前往 Codex。", "Account unverified. Refresh or use Codex.");
        if (state.Source?.ResetSource?.ResetCredits?.Credits is { Count: 0 })
            return Text("无法核实卡片信息，请刷新或前往 Codex。", "Card unverified. Refresh or use Codex.");
        return null;
    }

    internal static string Result(RateLimitResetUseStatus result) => result switch
    {
        RateLimitResetUseStatus.Reset => Text("已重置额度。", "Quota reset."),
        RateLimitResetUseStatus.AlreadyRedeemed => Text("上次重置已成功。", "The previous reset succeeded."),
        RateLimitResetUseStatus.NothingToReset => Text("当前无需重置。", "Nothing to reset."),
        RateLimitResetUseStatus.NoCredit => Text("本次选择已不可用，请刷新。", "Selection unavailable. Refresh quota."),
        RateLimitResetUseStatus.AccountUnverified => Text("无法核实账号，请刷新或前往 Codex。", "Account unverified. Refresh or use Codex."),
        _ => Text("重置未完成，请刷新后再试。", "Reset incomplete. Refresh and try again.")
    };
}
