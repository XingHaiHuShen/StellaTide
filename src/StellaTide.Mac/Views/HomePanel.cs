using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Views.Controls;
using StellaTide.Views.ViewModels;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal sealed partial record PanelLayout
{
    private static PanelLayout Home(QuotaPanel panel, Reading reading, SourcePanelState state,
        UpdateState update, MacActivityState? activity, (TokenHistory History, TokenSelection Selection)? tokens,
        UsageAnalysisPresentation? analysis, CreditDetails? credits, DateTimeOffset now, int availableHeight)
    {
        var sources = state.Preferences;
        bool agy = state.ViewingAntigravity;
        bool edit = !update.HandingOff && !state.Busy;
        var parts = new List<Part>();
        if (sources.SetupComplete && sources.CodexEnabled && activity?.Sessions.Count > 0)
        {
            var statuses = state.SessionStates ?? TaskbarActivityLayout.Order(activity.Sessions, out _);
            if (statuses.Length > 0)
            {
                string name = Text($"查看会话，共 {statuses.Length} 个", $"View sessions ({statuses.Length})");
                parts.Add(new Control(new(10, 11, 32, 32), name, Command.Sessions, "circle.grid.3x3.fill", edit)
                    { SessionStates = statuses });
            }
        }
        // Center the brand in the whole popover, independent of both tool groups.
        int titleWidth = Program.Chinese ? 38 : 84;
        int logo = (Width - 32 - titleWidth) / 2;
        parts.Add(new Logo(new(logo, 14, 26, 26), CenterWithTitle: true));
        parts.Add(new Caption(new(logo + 32, 16, titleWidth, 23),
            Localize("Sources_Brand"), LabelStyle.Heading));
        bool available = update.Release != null;
        parts.Add(new Control(new(304, 11, 32, 32), available
            ? Text("设置，有可用更新", "Settings, update available") : Localize("Common_Settings"),
            Command.Settings, "gearshape", Badge: available));
        Control Quit(int top) => new(new(302, top, 34, 30), Text("退出星汐", "Quit StellaTide"), Command.Quit, "power",
            Enabled: !update.HandingOff);
        int y = 55;
        if (!sources.HasAny || !sources.SetupComplete)
        {
            parts.Add(new Caption(new(Inset, y, Inner, 21),
                Text("还没有启用数据来源", "No data sources enabled"), LabelStyle.Limit));
            parts.Add(new Caption(new(Inset, y + 26, Inner, 36), state.InvalidSettings ? SourceSettingsPanel.Invalid :
                Text("选择要查看的客户端。设置和软件更新仍可使用。",
                    "Choose a client to see quota. Settings and updates are still available."),
                state.InvalidSettings ? LabelStyle.Warning : LabelStyle.Hint));
            parts.Add(new Control(new(14, y + 72, 280, 30), SourceSettingsPanel.Choose, Command.Sources, Enabled: edit));
            parts.Add(Quit(y + 72));
            return new(y + 114, parts);
        }

        var viewing = agy ? QuotaSource.Antigravity : QuotaSource.Codex;
        if (tokens?.History.Source != viewing) tokens = null;
        if (analysis?.Source != viewing) analysis = null;
        bool busy = agy ? state.Antigravity.Refreshing : reading.Refreshing;
        var refresh = analysis != null ? Text("刷新额度和用量数据", "Refresh quota and usage data") :
            tokens != null ? Text("刷新额度和 Token 活动", "Refresh quota and token activity") :
            agy ? Text("刷新 Antigravity 额度", "Refresh Antigravity quota") : Text("刷新额度", "Refresh quota");
        parts.Add(new Control(new(271, 11, 32, 32), refresh, Command.Refresh, "arrow.clockwise", edit && !busy));
        if (sources.BothEnabled)
        {
            parts.Add(new Control(new(14, y, 161, 30), "Codex", Command.ViewCodex, Enabled: edit) { Selected = !agy });
            parts.Add(new Control(new(177, y, 161, 30), "Antigravity", Command.ViewAntigravity, Enabled: edit) { Selected = agy });
            y += 39;
        }

        int start = y;
        if (agy)
            y = AntigravityOverview(parts, y, state, now, panel.TimeFormat, edit);
        else
        {
            if (panel.Warning.Length != 0)
            {
                parts.Add(new Caption(new(Inset, y, Inner, 34), panel.Warning, LabelStyle.Warning));
                y += 42;
            }
            if (state.OverviewEnabled && panel.Rows is { } rows)
            {
                if (rows.Length == 0 && panel.Warning.Length == 0)
                {
                    parts.Add(new Caption(new(Inset, y + 3, Inner, 21),
                        Text("正在读取 Codex 额度…", "Checking Codex quota…"), LabelStyle.Note));
                    y += 40;
                }
                foreach (var row in rows)
                {
                    if (row.Mode is MenuMode.FiveHours or MenuMode.Weekly)
                        AddPin(parts, new(Inset, y, Inner, 76), new(159, y, 26, 26),
                            row.Mode == MenuMode.FiveHours ? Command.PinCodexFiveHour : Command.PinCodexWeekly,
                            "Codex · " + row.Name, sources.Pinned == QuotaSource.Codex && row.Mode == state.CodexMode, edit);
                    Percentage(parts, y, row, row.Percent);
                    y += 76;
                }
            }
            if (credits != null)
            {
                var link = CreditPanel.Link(new(Inset, y + 2, Inner, CreditHeight - 4), credits,
                    now, reading.Failed, edit, panel.TimeFormat);
                if (y + CreditHeight + (tokens == null ? 0 : TokenHeight) + FooterHeight > Math.Min(600, availableHeight))
                    parts.Add(new Control(new(238, 11, 32, 32), $"{link.Title} · {link.Value}",
                        Command.Credits, "creditcard", link.Enabled));
                else
                {
                    parts.Add(new Rule(new(Inset, y, Inner, 1)));
                    parts.Add(link);
                    y += CreditHeight;
                }
            }
        }
        if (tokens is { } section)
        {
            parts.Add(new Rule(new(Inset, y, Inner, 1)));
            parts.Add(new TokenPanel(new(Inset, y + 1, Inner, TokenHeight - 1), section.History, section.Selection));
            y += TokenHeight;
        }
        if (analysis != null) y = AddAnalysis(parts, y, analysis, edit);
        if (start == y)
        {
            parts.Add(new Caption(new(Inset, y + 5, 175, 21), Text("当前没有可见模块", "No visible modules"), LabelStyle.Limit));
            parts.Add(new Control(new(196, y, 142, 30), Text("管理插件", "Manage plugins"), Command.PluginSettings,
                Enabled: edit));
            y += 40;
        }
        var sync = !agy ? panel.Sync : state.Antigravity is { Error: not null, Refreshing: false } ? Text("更新失败", "Update failed") :
            AntigravityDisplay.Sync(state.Antigravity, panel.TimeFormat);
        parts.Add(new Rule(new(Inset, y, Inner, 1)));
        parts.Add(new Control(new(14, y + 3, 284, 27), state.Footer(panel), Command.GeneralSettings, Enabled: edit));
        var source = agy ? "Antigravity" : panel.Plan.Length > 0 ? $"Codex · {panel.Plan}" : "Codex";
        parts.Add(new Caption(new(Inset, y + 32, 150, 18), sync, LabelStyle.Note));
        parts.Add(new Caption(new(172, y + 32, 124, 18), source, LabelStyle.Plan, true));
        parts.Add(Quit(y + 14));
        return new(y + FooterHeight, parts);
    }

    private static int AntigravityOverview(List<Part> parts, int y, SourcePanelState state, DateTimeOffset now,
        TimeFormatPreference timeFormat, bool edit)
    {
        var reading = state.Antigravity;
        if (reading.Error is { } error)
        {
            parts.Add(new Caption(new(Inset, y, Inner, 54), AntigravityDisplay.Problem(error), LabelStyle.Warning));
            parts.Add(new Control(new(14, y + 58, 324, 30), SourceSettingsPanel.Title, Command.Sources, Enabled: edit));
            return y + 98;
        }
        if (!state.OverviewEnabled) return y;
        if (reading.Quota is not { HasBuckets: true } quota)
        {
            parts.Add(new Caption(new(Inset, y + 4, Inner, 36), reading.Refreshing
                ? Text("正在读取 Antigravity 额度…", "Checking Antigravity quota…")
                : Text("当前登录方式未提供额度。", "No quota available for this sign-in."), LabelStyle.Hint));
            return y + 44;
        }
        var sources = state.Preferences;
        if (sources.Pinned == QuotaSource.Antigravity && AntigravityDisplay.Selected(reading, sources) == null)
        {
            parts.Add(new Caption(new(Inset, y, Inner, 36),
                Localize("SourceHome_SelectAnother"),
                LabelStyle.Warning));
            y += 42;
        }

        void Group(AntigravityGroup group, Command toggle, bool expanded)
        {
            var buckets = quota.GetBuckets(group);
            if (buckets.Count == 0) return;
            var name = AntigravityDisplay.GroupName(group);
            parts.Add(new Control(new(14, y, 324, 30), (expanded ? "▾  " : "▸  ") + name, toggle,
                Enabled: edit) { AccessibleName = (expanded ? Text("收起", "Collapse ") : Text("展开", "Expand ")) + name });
            y += 35;
            if (!expanded) return;
            const int gap = 20;
            int width = buckets.Count == 1 ? Inner : (Inner - gap) / 2;
            int x = Inset;
            // Reserve two lines for localized reset times, even when a tick
            // changes the countdown from one line to two.
            bool showBars = buckets.Any(b => b.Available && b.RemainingFraction.HasValue);
            int resetY = y + (showBars ? 64 : 52);
            int marginY = resetY + 36;
            int bottom = marginY + (buckets.Any(b => AntigravityDisplay.Weekly(b, now) != null) ? 24 : 6);
            foreach (var bucket in buckets.OrderBy(b => b.Period))
            {
                bool percent = bucket.Available && bucket.RemainingFraction.HasValue;
                var title = AntigravityDisplay.PeriodName(bucket.Period);
                parts.Add(new Caption(new(x, y, width, 18), title, LabelStyle.Note));
                if (bucket.Available)
                {
                    bool week = bucket.Period == AntigravityPeriod.Weekly;
                    var action = group == AntigravityGroup.Gemini
                        ? week ? Command.PinGeminiWeekly : Command.PinGeminiFiveHour
                        : week ? Command.PinThirdPartyWeekly : Command.PinThirdPartyFiveHour;
                    bool pinned = sources.Pinned == QuotaSource.Antigravity && sources.Group == group &&
                        sources.Window == (week ? DisplayedLimitPreference.Weekly : DisplayedLimitPreference.FiveHour);
                    AddPin(parts, new(x, y, width, bottom - y), new(x + width - 26, y + 20, 26, 26),
                        action, $"{name} · {title}", pinned, edit);
                }
                var value = AntigravityDisplay.Value(bucket);
                parts.Add(new Caption(new(x, y + 18, width - 30, 32), value, LabelStyle.QuotaAmount));
                var reset = bucket.Disabled ? Localize("SourceHome_Disabled") : bucket.Available
                    ? AntigravityDisplay.Reset(bucket, now, timeFormat) : Text("暂无可用读数", "Reading unavailable");
                // Keep the clock and its AM/PM marker together in a narrow column.
                if (width < Inner) reset = reset.Replace(" · ", "\n", StringComparison.Ordinal);
                parts.Add(new Caption(new(x, resetY, width, 36), reset, LabelStyle.Hint));
                if (percent)
                {
                    var row = new QuotaRow(title, bucket.RemainingFraction!.Value * 100, reset,
                        AntigravityDisplay.Weekly(bucket, now));
                    parts.Add(new Meter(new(x, y + 52, width, 7), row));
                    if (row.Pace is { } pace)
                        parts.Add(new Caption(new(x, marginY, width, 18), row.Margin,
                            row.Remaining >= pace ? LabelStyle.Positive : LabelStyle.Negative));
                }
                x += width + gap;
            }
            y = bottom;
        }
        Group(AntigravityGroup.Gemini, Command.ToggleGemini, state.GeminiExpanded);
        Group(AntigravityGroup.ThirdParty, Command.ToggleThirdParty, state.ShowThirdParty);
        return y;
    }

    private static void AddPin(List<Part> parts, Rect area, Rect button, Command action, string label, bool pinned, bool edit)
    {
        string name = (pinned ? Text("已设为常显", "Pinned") : Text("设为常显", "Pin to menu bar")) + " · " + label;
        parts.Add(new Control(button, name, action, pinned ? "pin.fill" : "pin", edit) { PinArea = area });
    }

    private static void Percentage(List<Part> parts, int y, QuotaRow row, string value)
    {
        parts.Add(new Caption(new(Inset, y + 2, 139, 22), row.Name, LabelStyle.Limit));
        parts.Add(new Caption(new(190, y + 4, 76, 18), Text("剩余", "Remaining"), LabelStyle.Note, true));
        parts.Add(new Caption(new(267, y - 1, 67, 25), value, LabelStyle.Value, true));
        parts.Add(new Meter(new(Inset, y + 29, Inner, 7), row));
        parts.Add(new Caption(new(Inset, y + 43, row.Pace.HasValue ? 214 : Inner, 18), row.Reset, LabelStyle.Note));
        if (row.Pace is { } pace)
            parts.Add(new Caption(new(233, y + 43, 101, 18), row.Margin,
                row.Remaining >= pace ? LabelStyle.Positive : LabelStyle.Negative, true));
    }
}
