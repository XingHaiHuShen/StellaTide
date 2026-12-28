using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Views.ViewModels;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

// One render snapshot. Viewing and the disclosure buttons belong to this
// popover only. The menu and footer always resolve the saved selection.
internal sealed record SourcePanelState(
    SourcePreferences Preferences, AntigravityReading Antigravity, QuotaSource Viewing,
    bool GeminiExpanded = true, bool? ThirdPartyExpanded = null, bool OverviewEnabled = true,
    bool IconOnly = false, bool Busy = false, bool InvalidSettings = false, MenuMode CodexMode = MenuMode.FiveHours)
{
    internal CodexTurnStatus[]? SessionStates { get; init; }

    internal bool ShowThirdParty => ThirdPartyExpanded ?? AntigravityDisplay.ExpandThirdParty(Antigravity.Quota);

    internal bool ViewingAntigravity => Preferences.AntigravityEnabled &&
        (!Preferences.CodexEnabled || Viewing == QuotaSource.Antigravity);

    private static string ShortGroup(AntigravityGroup group) => group == AntigravityGroup.Gemini
        ? "Gemini" : Text("反重力 · 共享", "AG · Shared");

    private static string Period(DisplayedLimitPreference preference) => preference switch
    {
        DisplayedLimitPreference.Weekly => Text("每周", "Weekly"),
        DisplayedLimitPreference.MostConstrained => Text("最低剩余", "Lowest"),
        _ => Text("5 小时", "5h")
    };

    internal string Selection
    {
        get
        {
            if (!Preferences.HasAny) return Text("未启用来源", "No sources");
            if (Preferences.Pinned == QuotaSource.Antigravity)
                return $"{ShortGroup(Preferences.Group)} · {Period(Preferences.Window)}";
            return "Codex · " + (CodexMode switch
            {
                MenuMode.Weekly => Text("每周", "Weekly"),
                MenuMode.Lowest => Text("最低剩余", "Lowest"),
                _ => Text("5 小时", "5h")
            });
        }
    }

    internal string Footer(QuotaPanel codex)
    {
        string prefix = IconOnly ? Text("仅图标", "Icon only") : Text("常显", "Pinned");
        var label = $"{prefix} · {Selection}";
        if (Preferences.Pinned == QuotaSource.Codex)
        {
            if (!codex.Options.Contains(CodexMode) && codex.Selected is MenuMode.Weekly or MenuMode.FiveHours)
                label += Fallback(codex.Selected == MenuMode.Weekly);
        }
        else if (AntigravityDisplay.Selected(Antigravity, Preferences) is { } selected)
        {
            bool weekly = selected.Period == AntigravityPeriod.Weekly;
            if (Preferences.Window != DisplayedLimitPreference.MostConstrained &&
                weekly != (Preferences.Window == DisplayedLimitPreference.Weekly)) label += Fallback(weekly);
        }
        else if (Antigravity.Quota != null || Antigravity.Error != null)
            label += Text("（暂无）", " (unavailable)");
        return label;
    }

    private static string Fallback(bool weekly) => weekly
        ? Text("（暂显每周）", " (now weekly)") : Text("（暂显 5 小时）", " (now 5h)");

    internal (string Title, string Tooltip) Menu(QuotaPanel codex)
    {
        if (!Preferences.HasAny || !Preferences.SetupComplete)
            return ("", "StellaTide · " + Text("选择数据来源", "Choose data sources"));
        if (Preferences.Pinned == QuotaSource.Codex)
        {
            var title = Preferences.BothEnabled ? "Codex " + codex.Title : codex.Title;
            var tooltip = Preferences.BothEnabled ? "Codex · " + codex.Tooltip : codex.Tooltip;
            return (IconOnly ? "" : title, tooltip);
        }

        var selected = AntigravityDisplay.Selected(Antigravity, Preferences);
        var group = Preferences.Group;
        var value = AntigravityDisplay.Value(selected);
        var period = selected == null ? Period(Preferences.Window) : AntigravityDisplay.PeriodName(selected.Period);
        var details = AntigravityDisplay.Sync(Antigravity, codex.TimeFormat);
        var fallback = selected?.Period == AntigravityPeriod.Weekly &&
            Preferences.Window == DisplayedLimitPreference.FiveHour ? Localize("Sources_ShortWeekly") + " " : "";
        return (IconOnly ? "" : $"{ShortGroup(group)} {fallback}{value}",
            $"Antigravity · {AntigravityDisplay.GroupName(group)} · {period} · {value}\n{details}");
    }
}
