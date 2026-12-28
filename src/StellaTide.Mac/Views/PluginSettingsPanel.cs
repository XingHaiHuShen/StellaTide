using System.Globalization;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal static class PluginSettingsPanel
{
    private static List<Part> Header(bool usage, bool handingOff, bool codex = true)
    {
        var parts = new List<Part>
        {
            new Logo(new(18, 14, 26, 26)),
            new Caption(new(52, 16, 202, 23), Localize("Settings_TabPlugins"), LabelStyle.Heading),
            new Control(new(261, 12, 76, 30), Text("返回", "Back"), Command.Settings, Enabled: !handingOff),
            new Rule(new(18, 53, 316, 1))
        };
        var modules = Localize("Settings_GroupDetailedModules");
        var usageTitle = Localize("Settings_GroupUsageDisplay");
        parts.Add(usage
            ? new Control(new(14, 62, 154, 30), modules, Command.PluginSettings, Enabled: !handingOff)
            : new Caption(new(18, 67, 150, 21), modules, LabelStyle.Limit));
        if (codex)
            parts.Add(usage
                ? new Caption(new(184, 67, 150, 21), usageTitle, LabelStyle.Limit, true)
                : new Control(new(184, 62, 154, 30), usageTitle, Command.UsageSettings, Enabled: !handingOff));
        return parts;
    }

    internal static PanelLayout Build(PluginCatalog catalog, bool handingOff, MacActivityState? activity = null,
        SourcePanelState? sources = null)
    {
        var saved = sources?.Preferences ?? SourcePreferences.Legacy;
        bool locked = handingOff || sources?.Busy == true;
        var parts = Header(usage: false, locked, saved.CodexEnabled);
        parts.Add(new Control(new(14, 99, 151, 30), SourceSettingsPanel.Title, Command.Sources, Enabled: !locked));
        string status = saved.BothEnabled ? "Codex · Antigravity" : saved.CodexEnabled ? "Codex" :
            saved.AntigravityEnabled ? "Antigravity" : Text("未启用", "None enabled");
        parts.Add(new Caption(new(170, 105, 164, 20), status, LabelStyle.Note, true));
        parts.Add(new Rule(new(18, 138, 316, 1)));
        int y = 146;
        foreach (var option in catalog.Options)
        {
            bool codexOnly = option.Id != PluginOption.Overview.Id;
            if (codexOnly && !saved.CodexEnabled) continue;
            var name = Localize(option.TitleResourceKey);
            if (codexOnly && saved.BothEnabled) name += " · Codex";
            parts.Add(new PluginSwitch(new(18, y, 316, 26), option.Id, name,
                catalog.Selection.IsEnabled(option.Id), !locked && saved.HasAny));
            y += 30;
        }
        if (saved.CodexEnabled && catalog.SessionActivity is { } monitoring)
        {
            parts.Add(new Rule(new(18, y + 4, 316, 1)));
            ActivitySetupPanel.AddEntry(parts, y + 12, activity ?? new(monitoring.Enabled), locked);
            parts.Add(new Rule(new(18, y + 50, 316, 1)));
            y += 60;
        }
        if (!saved.CodexEnabled)
        {
            parts.Add(new Caption(new(18, y, 316, 54), saved.AntigravityEnabled
                ? Text("Antigravity 仅提供额度概览。关闭概览后，菜单栏仍显示常显额度。",
                    "Antigravity provides quota only. Hiding Overview keeps the menu bar reading.")
                : Text("选择数据来源后即可设置首页模块。", "Choose a data source to customize the home panel."),
                LabelStyle.Hint));
            return new(y + 64, parts);
        }
        parts.Add(new Caption(new(18, y, 316, 48),
            Text("概览显示额度和重置时间。关闭后，菜单栏额度、错误提示和会话仍会显示。",
                "Overview shows quota and reset times. Menu bar quota, errors and sessions stay visible."),
            LabelStyle.Hint));
        parts.Add(new Caption(new(18, y + 52, 316, 48),
            Text("额度与限制显示余额、消费限制、重置次数和模型专属限制。没有相关数据时自动隐藏。",
                "Credits & Limits shows balances, spending limits, resets and model limits when available."),
            LabelStyle.Hint));
        parts.Add(new Caption(new(18, y + 104, 316, 82),
            Text("Token 活动显示近 28 天用量和账号汇总。缺少记录的日期用本机日志补齐，可能包含共用 Codex 目录的其他账号。关闭后停止统计。",
                "Token activity shows 28 days and account totals. Local logs fill missing days and may include other accounts using the same Codex folder. Turn off to stop tracking."),
            LabelStyle.Hint));
        return new(y + 198, parts);
    }

    internal static PanelLayout Usage(MacResetState state, bool handingOff,
        TimeFormatPreference timeFormat = TimeFormatPreference.Automatic)
    {
        var parts = Header(usage: true, handingOff);
        var automatic = state.Automatic;
        bool enabled = automatic?.Enabled == true;
        // Revocation must remain available during preflight and storage failures.
        bool canEnable = automatic is { CanEnable: true, PreferenceError: false, IsRunning: false } &&
            state is { Ready: true, Busy: false, StorageError: false };
        parts.Add(new Control(new(18, 100, 316, 26), Localize("AutoReset_Title"), Command.ToggleAutoReset,
            Enabled: !handingOff && (enabled || canEnable), Checked: enabled) { AutoReset = automatic });
        parts.Add(new Caption(new(18, 132, 316, 64),
            Text("每个账号默认关闭。星汐运行时，只在重置卡到期前最后 60 秒、通用额度已有消耗时尝试用卡。",
                "Off by default for each account. While running, StellaTide only tries a reset in its final 60 seconds if you’ve used general quota."),
            LabelStyle.Hint));
        parts.Add(new Rule(new(18, 202, 316, 1)));
        parts.Add(new Caption(new(18, 215, 166, 21), Text("当前账号", "Current account"), LabelStyle.Limit));
        var status = automatic switch
        {
            null => Text("只读", "Read-only"),
            { PreferenceError: true } => Text("已暂停", "Paused"),
            { CanEnable: false } => Text("等待核实", "Unverified"),
            _ => enabled ? Text("已开启", "On") : Text("已关闭", "Off")
        };
        parts.Add(new Caption(new(190, 217, 144, 20), status, LabelStyle.DetailValue, true));

        int y = 244;
        void Message(string text, bool warning = false, int height = 36)
        {
            parts.Add(new Caption(new(18, y, 316, height), text, warning ? LabelStyle.Warning : LabelStyle.Hint));
            y += height + 6;
        }

        bool retry = false;
        if (handingOff)
            Message(Text("更新交接中，暂时无法更改设置。", "Settings are locked during the update."), height: 20);
        else if (automatic is null)
            Message(Text("本机暂时无法用卡。请检查是否已运行另一份星汐，以及数据目录的访问权限。",
                "Resets unavailable. Check for another running copy of StellaTide and verify folder access."), true, 54);
        else if (automatic.PreferenceError)
            Message(Localize("AutoReset_Paused"), true, 86);
        else if (state.StorageError)
            Message(Text("无法访问用卡记录。请检查数据目录权限并刷新额度。",
                "Reset records unavailable. Check folder access and refresh quota."), true);
        else if (automatic.IsRunning)
            Message(Localize("AutoReset_Running"), height: 20);
        else if (state.Busy)
            Message(Text("正在处理用卡请求…", "Processing a reset request…"), height: 20);
        else if (!automatic.CanEnable)
            Message(Localize("AutoReset_Unavailable"));
        else if (!state.Ready)
            Message(Text("请刷新额度以核实当前账号。", "Refresh quota to verify the current account."), true);
        else if (enabled && automatic.NextAttemptAt is { } next)
        {
            // A pending manual reset blocks automatic use. Only show a retry
            // when the original request and the scheduler both allow it.
            retry = state.Pending && state.Original is { RetryAt: { } earliest, AutomaticExpiry: { } expiry } &&
                next >= earliest && next < expiry;
            if (!state.Pending || retry)
            {
                var local = next.ToLocalTime();
                var date = local.ToString(Text("yyyy年M月d日", "MMM d, yyyy"), CultureInfo.InvariantCulture);
                var action = retry ? Text("下次自动重试", "Next automatic retry") : Text("下次检查", "Next check");
                Message($"{action} · {date} {TimeTextFormatter.FormatTimeWithSeconds(local, timeFormat)}");
            }
        }
        else if (enabled && !state.Pending)
            Message(Localize("AutoReset_Waiting"));

        if (retry)
            Message(Text("用卡结果待确认。重试将沿用原请求。", "Reset unconfirmed. The retry uses the original request."), true);
        else if (state.Pending)
            Message(state.CanRetry ? Text("用卡结果待确认。请先刷新，再到「额度与限制」查看能否重试。",
                    "Reset unconfirmed. Refresh, then check Credits & Limits for a retry.")
                : Text("用卡结果待确认。请刷新额度或在 Codex 核对。", "Reset unconfirmed. Refresh quota or check Codex."), true);
        if (automatic is { Enabled: true, CanEnable: true, IsRunning: false, LastResult: { } result } &&
            !(state.Pending && result == RateLimitResetUseStatus.Failed))
        {
            var (text, warning) = LastResult(result);
            Message(text, warning);
        }
        parts.Add(new Rule(new(18, y + 2, 316, 1)));
        parts.Add(new Caption(new(18, y + 15, 316, 54),
            Text("每个账号只在一台设备上开启。星汐无法检测其他设备的开关。",
                "Enable this on only one device per account. StellaTide can’t check other devices’ settings."), LabelStyle.Hint));
        parts.Add(new Caption(new(18, y + 71, 316, 36),
            Text("隐藏首页模块不会关闭自动用卡。", "Hiding home modules leaves this setting unchanged."), LabelStyle.Hint));
        return new(y + 117, parts);
    }

    private static (string Text, bool Warning) LastResult(RateLimitResetUseStatus result) => result switch
    {
        RateLimitResetUseStatus.Reset or RateLimitResetUseStatus.AlreadyRedeemed => (Localize("AutoReset_Success"), false),
        RateLimitResetUseStatus.NothingToReset => (Localize("AutoReset_Skipped"), false),
        RateLimitResetUseStatus.NoCredit => (Text("上次检查时该重置卡已不可用。",
            "The selected reset was unavailable at the last check."), false),
        RateLimitResetUseStatus.AccountUnverified => (Text("上次未能核实账号，已跳过。",
            "Last check skipped. The account could not be verified."), true),
        RateLimitResetUseStatus.TimedOut => (Text("上次自动用卡超时，请核对额度。",
            "The last automatic reset timed out. Check your quota."), true),
        _ => (Localize("AutoReset_Failed"), true)
    };
}
