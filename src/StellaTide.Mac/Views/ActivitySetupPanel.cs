using StellaTide.Application;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal static class ActivitySetupPanel
{
    internal static void AddEntry(List<Part> parts, int y, MacActivityState activity, bool handingOff)
    {
        parts.Add(new Caption(new(18, y + 6, 170, 19), Localize("Settings_SessionActivity"), LabelStyle.Limit));
        var manage = !activity.Enabled ? Text("设置…", "Set up…")
            : activity.Titles != null ? Text("已开启 · 管理", "On · Manage") : Text("查看状态", "View status");
        parts.Add(new Control(new(190, y, 148, 30), manage, Command.ActivitySettings, Enabled: !handingOff));
    }

    internal static PanelLayout Build(MacActivityState activity)
    {
        var parts = new List<Part>
        {
            new Logo(new(18, 14, 26, 26)),
            new Caption(new(52, 16, 202, 23), Localize("Settings_SessionActivity"), LabelStyle.Heading)
        };
        if (activity.Preview is { } preview) return Preview(parts, preview, activity.Busy);

        var status = activity.Status;
        bool busy = activity.Busy;
        parts.Add(new Control(new(261, 12, 76, 30), Text("返回", "Back"), Command.ActivityBack));
        parts.Add(new Rule(new(18, 53, 316, 1)));
        parts.Add(new Caption(new(18, 69, 184, 21), Status(activity), LabelStyle.Limit));
        parts.Add(new Control(new(207, 63, 131, 30), busy ? Text("检查中…", "Checking…") :
            Localize("Common_CheckAgain"), Command.CheckActivity, Enabled: !busy));
        parts.Add(new Caption(new(18, 99, 316, 64), Hint(activity),
            activity.Issue == ActivityIssue.None ? LabelStyle.Hint : LabelStyle.Warning));

        bool install = status?.State is ActivityHookSetupState.NotInstalled or ActivityHookSetupState.UpdateRequired;
        bool remove = status?.HasInstalledHandlers == true;
        int y = 166;
        if (activity.Enabled || status?.State is ActivityHookSetupState.Active or ActivityHookSetupState.ApprovalRequired
            or ActivityHookSetupState.Modified or ActivityHookSetupState.InstalledStatusUnavailable)
        {
            parts.Add(new Control(new(14, y, 324, 30),
                activity.Enabled ? Text("关闭监测，保留钩子", "Turn off and keep hooks") : Text("开启监测", "Turn on monitoring"),
                Command.ToggleActivity, Enabled: !busy));
            y += 35;
        }
        if (install)
        {
            parts.Add(new Control(new(14, y, remove ? 160 : 324, 30),
                remove ? Text("预览更新…", "Review update…") : Text("预览安装…", "Review installation…"),
                Command.PreviewHooks, Enabled: !busy));
        }
        if (remove)
        {
            parts.Add(new Control(new(install ? 178 : 14, y, install ? 160 : 324, 30),
                Text("预览移除…", "Review removal…"), Command.PreviewRemoval, Enabled: !busy));
        }
        if (install || remove) y += 36;
        return new(y + 8, parts);
    }

    private static PanelLayout Preview(List<Part> parts, ActivityHookChangePreview preview, bool busy)
    {
        bool install = preview.Kind == ActivityHookChangeKind.Install;
        parts.Add(new Control(new(261, 12, 76, 30), Localize("Common_Cancel"), Command.CancelHooks, Enabled: !busy));
        parts.Add(new Rule(new(18, 53, 316, 1)));
        parts.Add(new Caption(new(18, 68, 316, 21), Text("预览 hooks.json 改动", "Review hooks.json changes"), LabelStyle.Limit));
        parts.Add(new Caption(new(18, 98, 316, 64), install
            ? Text("确认后将启用会话监测。请在 Codex 的 /hooks 中核对并信任以下五项命令，监测才会开始。",
                "After installation, review and trust all five hooks in Codex /hooks. Monitoring starts only after you grant trust.")
            : Text("确认后将关闭监测，只移除下面列出的星汐钩子。其余配置保留。",
                "This turns off monitoring and removes only the listed StellaTide hooks. Other settings stay in place."),
            LabelStyle.Hint));
        parts.Add(new ScrollText(new(18, 165, 316, 156), preview.HasChanges ? preview.ProposedContent :
            Text("没有可应用的改动，请返回后重新检查。", "No changes to apply. Go back and check again.")));
        parts.Add(new Control(new(14, 338, 324, 30),
            install ? Text("确认安装并启用", "Install and enable") : Text("确认移除", "Remove hooks"),
            Command.ApplyHooks, Enabled: preview.HasChanges && !busy));
        return new(382, parts);
    }

    private static string Status(MacActivityState activity) => activity.Issue switch
    {
        ActivityIssue.None or ActivityIssue.Setup when activity.PendingCheck == ActivityHookChangeKind.Install =>
            Text("钩子已安装", "Hooks installed"),
        ActivityIssue.None or ActivityIssue.Setup when activity.PendingCheck == ActivityHookChangeKind.Uninstall =>
            Text("钩子已移除", "Hooks removed"),
        ActivityIssue.Listener => Text("连接失败", "Listener unavailable"),
        ActivityIssue.Setup => Text("检查失败", "Check failed"),
        ActivityIssue.Change => Text("更改未完成", "Change failed"),
        _ => activity.Status?.State switch
        {
            ActivityHookSetupState.NotInstalled => Text("尚未安装钩子", "Hooks not installed"),
            ActivityHookSetupState.UpdateRequired => Text("需要更新钩子", "Update hooks"),
            ActivityHookSetupState.ApprovalRequired => Text("等待信任", "Trust required"),
            ActivityHookSetupState.Modified => Text("钩子已变更", "Hooks changed"),
            ActivityHookSetupState.HooksDisabled => Text("钩子已停用", "Hooks disabled"),
            ActivityHookSetupState.Active => activity.Enabled ? Text("监测中", "Monitoring") : Localize("Activity_Off"),
            ActivityHookSetupState.InstalledStatusUnavailable => Text("暂时无法核实", "Trust unavailable"),
            ActivityHookSetupState.Error => Localize("Activity_SetupUnavailable"),
            _ => Text("正在检查…", "Checking…")
        }
    };

    private static string Hint(MacActivityState activity) => activity.Issue switch
    {
        ActivityIssue.None when activity.Busy && activity.PendingCheck != null =>
            Text("正在核实更新后的配置…", "Checking the updated configuration…"),
        ActivityIssue.Listener when activity.SocketPathTooLong =>
            Text("用户主目录下的监听路径超过 103 个 UTF-8 字节。路径缩短后再重新检查。MAC_ACTIVITY_PATH",
                "The socket path under your home folder exceeds 103 UTF-8 bytes. Check again after shortening it. MAC_ACTIVITY_PATH"),
        ActivityIssue.Listener => Text("无法打开本机监听。请检查是否已运行另一份星汐，或检查用户目录权限。MAC_ACTIVITY_SOCKET",
            "Check for another running copy or restricted home folder access. MAC_ACTIVITY_SOCKET"),
        ActivityIssue.Setup when activity.PendingCheck == ActivityHookChangeKind.Install =>
            Text("尚未核实信任状态，监测暂停。请在 Codex 的 /hooks 中核对五项命令，然后重新检查。MAC_ACTIVITY_CHECK",
                "Monitoring is paused. Review all five hooks in Codex /hooks, then check trust again. MAC_ACTIVITY_CHECK"),
        ActivityIssue.Setup when activity.PendingCheck == ActivityHookChangeKind.Uninstall =>
            Text("监测已关闭。暂时无法复核配置，请重新检查。MAC_ACTIVITY_CHECK",
                "Monitoring is off. The configuration could not be verified. Check again. MAC_ACTIVITY_CHECK"),
        ActivityIssue.Setup => Text("请检查 Codex 位置及配置目录权限，然后重试。MAC_ACTIVITY_CHECK",
            "Check the Codex executable and configuration folder access. MAC_ACTIVITY_CHECK"),
        ActivityIssue.Change => Text("配置可能已变化或无法写入。请重新检查，确认预览后再试。MAC_ACTIVITY_EDIT",
            "Configuration changed or could not be written. Check again and review the changes. MAC_ACTIVITY_EDIT"),
        _ => activity.Status?.State switch
        {
            ActivityHookSetupState.NotInstalled => Text("安装五项 Codex 钩子后，菜单栏会用点阵显示本机会话。你可以先查看将要添加的命令。",
                "Review five Codex hooks to show local sessions as dots in the menu bar."),
            ActivityHookSetupState.UpdateRequired => Text("应用位置或钩子有变化。请先预览更新，再到 Codex 的 /hooks 核对命令。",
                "The app moved or the hooks changed. Review the update, then check the commands in Codex /hooks."),
            ActivityHookSetupState.ApprovalRequired or ActivityHookSetupState.Modified =>
                Text("请在 Codex 中输入 /hooks，核对并信任星汐的五项钩子，然后重新检查。",
                    "Enter /hooks in Codex. Review and trust all five StellaTide hooks, then check again."),
            ActivityHookSetupState.HooksDisabled => Text("Codex 已停用钩子。请在 Codex 中启用后重新检查。",
                "Enable hooks in Codex, then check again."),
            ActivityHookSetupState.Active => activity.Enabled
                ? Text("菜单栏每个点代表一个会话，超过 25 个显示总数。点开星汐查看详情，在 Codex 中处理授权和回答。",
                    "One dot per session, a count above 25. Open StellaTide for details. Handle approvals and questions in Codex.")
                : Text("已信任五项钩子。开启后，菜单栏会显示会话状态。", "All five hooks are trusted. Turn on monitoring for menu bar dots."),
            ActivityHookSetupState.InstalledStatusUnavailable => Text("钩子已安装。请检查所选的 Codex CLI 支持 /hooks，且配置目录与日常使用的一致。",
                "Hooks are installed. Check that the selected CLI supports /hooks and uses the same configuration as your session."),
            ActivityHookSetupState.Error when activity.Status.Detail == "unsafeLocation" =>
                Text("请将星汐移到「应用程序」并重新打开，再设置钩子。", "Move StellaTide to Applications and reopen it before setting up hooks."),
            ActivityHookSetupState.Error when activity.Status.Detail == "hookConflict" =>
                Text("自定义钩子组中已有相同的星汐命令。请检查 hooks.json，避免重复运行。MAC_ACTIVITY_CONFLICT",
                    "A custom group already includes a StellaTide command. Check hooks.json for duplicates. MAC_ACTIVITY_CONFLICT"),
            ActivityHookSetupState.Error => Text("请检查 Codex 的 hooks.json、config.toml 格式和目录权限。MAC_ACTIVITY_CONFIG",
                "Check the Codex folder permissions, hooks.json and config.toml. MAC_ACTIVITY_CONFIG"),
            _ => ""
        }
    };
}
