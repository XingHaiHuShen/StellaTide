using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Views.ViewModels;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

// One render snapshot. Viewing and the disclosure buttons belong to this
// popover only. The menu and footer always resolve the saved selection.
internal sealed record SourcePanelState(
    SourcePreferences Preferences, AntigravityReading Antigravity, QuotaSource Viewing,
    bool? GeminiExpanded = null, bool? ThirdPartyExpanded = null, bool OverviewEnabled = true,
    bool IconOnly = false, bool Busy = false, bool InvalidSettings = false, MenuMode CodexMode = MenuMode.FiveHours)
{
    internal CodexTurnStatus[]? SessionStates { get; init; }

    internal bool ShowGemini => GeminiExpanded ?? !AntigravityDisplay.ExpandThirdParty(Antigravity.Quota);
    internal bool ShowThirdParty => ThirdPartyExpanded ?? AntigravityDisplay.ExpandThirdParty(Antigravity.Quota);

    internal bool ViewingAntigravity => Preferences.AntigravityEnabled &&
        (!Preferences.CodexEnabled || Viewing == QuotaSource.Antigravity);

    private static string ShortGroup(AntigravityGroup group) => group == AntigravityGroup.Gemini
        ? "Gemini" : Localize("Sources_Shared");

    private static string Period(DisplayedLimitPreference preference) => preference switch
    {
        DisplayedLimitPreference.Weekly => Localize("Sources_Weekly"),
        DisplayedLimitPreference.MostConstrained => Localize("Sources_Minimum"),
        _ => Localize("Sources_FiveHours")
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
                MenuMode.Weekly => Localize("Sources_Weekly"),
                MenuMode.Lowest => Localize("Sources_Minimum"),
                _ => Localize("Sources_FiveHours")
            });
        }
    }

    internal string Footer(QuotaPanel codex)
    {
        string prefix = IconOnly ? Text("仅图标", "Icon only") : Localize("Sources_Pinned");
        var label = $"{prefix} · {Selection}";
        if (Preferences.Pinned == QuotaSource.Codex)
        {
            label += codex.Fallback;
        }
        else
        {
            var periods = AntigravityDisplay.Periods(Antigravity, Preferences);
            if (periods.IsFallback) label += Fallback(periods.Selected?.Period == AntigravityPeriod.Weekly);
            else if (periods.Selected == null && (Antigravity.Quota != null || Antigravity.Error != null))
                label += Localize("Sources_Unavailable");
        }
        return label;
    }

    private static string Fallback(bool weekly) => weekly
        ? Localize("Sources_ShowingWeekly") : Localize("Sources_ShowingFiveHours");

    internal (string Title, string Tooltip) Menu(QuotaPanel codex)
    {
        if (!Preferences.HasAny || !Preferences.SetupComplete)
            return ("", "StellaTide · " + Localize("Sources_SetupTitle"));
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
