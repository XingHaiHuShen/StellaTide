using StellaTide.Application.Plugins;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal static class PluginSettingsPanel
{
    internal static PanelLayout Build(PluginCatalog catalog, bool handingOff)
    {
        var parts = new List<Part>
        {
            new Logo(new(18, 14, 26, 26)),
            new Caption(new(52, 16, 202, 23), Localize("Settings_TabPlugins"), LabelStyle.Heading),
            new Control(new(261, 12, 76, 30), Text("返回", "Back"), Command.Settings),
            new Rule(new(18, 53, 316, 1)),
            new Caption(new(18, 67, 316, 21), Localize("Settings_GroupDetailedModules"), LabelStyle.Limit)
        };
        int y = 94;
        foreach (var option in catalog.Options)
        {
            parts.Add(new PluginSwitch(new(18, y, 316, 26), option.Id, Localize(option.TitleResourceKey),
                catalog.Selection.IsEnabled(option.Id), !handingOff));
            y += 30;
        }
        parts.Add(new Caption(new(18, y, 316, 48),
            Text("概览显示额度和重置时间。关闭后，菜单栏额度、错误提示和会话仍会显示。",
                "Overview shows quota and reset times. Menu bar quota, errors and sessions stay visible."),
            LabelStyle.Hint));
        parts.Add(new Caption(new(18, y + 52, 316, 82),
            Text("Token 活动显示近 28 天用量和账号汇总。缺少记录的日期用本机日志补齐，可能包含共用 Codex 目录的其他账号。关闭后停止统计。",
                "Token activity shows 28 days and account totals. Local logs fill missing days and may include other accounts using the same Codex folder. Turn off to stop tracking."),
            LabelStyle.Hint));
        return new(y + 146, parts);
    }
}
