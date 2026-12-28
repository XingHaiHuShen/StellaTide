using StellaTide.Application;
using StellaTide.Views.ViewModels;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal static class SourceSettingsPanel
{
    internal static string Title => Text("数据来源", "Data sources");
    internal static string Choose => Text("选择数据来源", "Choose data sources");
    internal static string Invalid => Text("来源设置无法读取。请重新选择要连接的客户端。",
        "Source settings could not be read. Choose the clients to connect again.");

    internal static PanelLayout Build(SourcePanelState state, Reading reading, bool handingOff)
    {
        var sources = state.Preferences;
        var agy = state.Antigravity;
        bool setup = !sources.SetupComplete;
        bool edit = !handingOff && !state.Busy;
        var parts = new List<Part>
        {
            new Logo(new(18, 14, 26, 26)),
            new Caption(new(52, 16, setup ? 276 : 200, 23), setup ? Choose : Title, LabelStyle.Heading),
            new Rule(new(18, 53, 316, 1))
        };
        if (!setup) parts.Add(new Control(new(261, 12, 76, 30), Text("返回", "Back"), Command.FinishSources, Enabled: edit));
        int y = 63;
        void Message(string text, int height = 36, bool problem = false)
        {
            parts.Add(new Caption(new(18, y, 316, height), text, problem ? LabelStyle.Warning : LabelStyle.Hint));
            y += height + 6;
        }
        void Source(string name, Command action, bool enabled, string status)
        {
            parts.Add(new Control(new(18, y, 166, 26), name, action, Enabled: edit, Checked: enabled));
            parts.Add(new Caption(new(188, y + 5, 146, 19), status, LabelStyle.Note, true));
            y += 30;
        }

        if (state.InvalidSettings) Message(Invalid, problem: true);
        string off = Text("未启用", "Off");
        string connecting = Text("正在连接…", "Connecting…");
        string connected = Text("已连接", "Connected");
        string failed = Text("需要检查", "Check connection");
        Source("Codex", Command.ToggleCodex, sources.CodexEnabled,
            setup ? "" : !sources.CodexEnabled ? off : reading.Refreshing ? connecting : reading.Failed ? failed :
            reading.Snapshot == null ? Text("尚未更新", "No reading") : connected);
        Message(Text("额度、重置卡、Token 活动，可选用量分析和会话监测。",
            "Quota, resets and token activity. Optional usage analysis and session monitoring."));
        if (!setup && sources.CodexEnabled && reading.Error is { } error)
            Message(QuotaPanel.Problem(error), problem: true);

        parts.Add(new Rule(new(18, y, 316, 1)));
        y += 9;
        Source("Antigravity", Command.ToggleAntigravity, sources.AntigravityEnabled,
            setup ? "" : !sources.AntigravityEnabled ? off : agy.Refreshing ? connecting : agy.Error != null ? failed :
            agy.Quota == null ? Text("尚未更新", "No reading") : !agy.Quota.HasBuckets ? Text("暂无额度", "No quota") : connected);
        Message(Text("沿用官方 agy 1.6.4 登录只读查询额度，支持本机 Token 活动和可选用量分析。",
            "Quota via the official agy 1.6.4 sign-in. Local token activity and optional usage analysis."));
        if (!setup && sources.AntigravityEnabled)
        {
            if (agy.Error is { } issue) Message(AntigravityDisplay.Problem(issue), 54, problem: true);
            parts.Add(new Caption(new(18, y, 316, 20), sources.AgyPath ?? Text("自动查找 agy", "Find agy automatically"),
                LabelStyle.Path));
            y += 24;
            var enabled = edit && !agy.Refreshing;
            parts.Add(new Control(new(14, y, 116, 30), Text("选择 agy…", "Choose agy…"), Command.ChooseAgy,
                Enabled: enabled));
            parts.Add(new Control(new(132, y, 106, 30), Text("自动查找", "Automatic"), Command.AutomaticAgy,
                Enabled: enabled && sources.AgyPath != null));
            parts.Add(new Control(new(240, y, 98, 30), Text("重新检测", "Recheck"), Command.RetryAgy,
                Enabled: enabled));
            y += 39;
        }
        parts.Add(new Rule(new(18, y, 316, 1)));
        y += 12;
        if (setup)
        {
            Message(Text("可多选。点「完成」后，星汐才会连接所选客户端。",
                "Select one or both. StellaTide connects only after you choose Done."));
            parts.Add(new Control(new(14, y, 162, 30), Text("稍后设置", "Set up later"), Command.SkipSources, Enabled: edit));
            parts.Add(new Control(new(176, y, 162, 30), Text("完成", "Done"), Command.FinishSources,
                Enabled: edit && sources.HasAny));
            y += 34;
        }
        else if (state.Busy) Message(Text("正在切换来源…", "Updating sources…"), 20);
        else if (sources.HasAny)
            Message(Text($"当前常显 · {state.Selection}\n可在「通用」中更改。", $"Pinned · {state.Selection}\nChange this in General."));
        else Message(Text("已停止所有来源的查询和会话监测。", "All source queries and session monitoring are off."));
        return new(y + 10, parts);
    }
}
