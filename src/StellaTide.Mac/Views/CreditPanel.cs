using System.Globalization;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Mac.Infrastructure.AppKit;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

// Keep only the two page indices while the detail page is open. A refresh
// can shrink either list, even if the other one stays on its current page.
internal sealed class CreditPages
{
    internal const int PageSize = 2;
    private object? _scope;
    internal int Resets { get; private set; }
    internal int Models { get; private set; }

    internal void SelectAccount(object? scope)
    {
        if (!ReferenceEquals(scope, _scope)) Resets = Models = 0;
        _scope = scope;
    }

    internal void Move(Command command)
    {
        switch (command)
        {
            case Command.PreviousCredits: Resets--; break;
            case Command.NextCredits: Resets++; break;
            case Command.PreviousModels: Models--; break;
            case Command.NextModels: Models++; break;
        }
    }

    internal static int Count(int rows) => (rows + PageSize - 1) / PageSize;

    internal void Clamp(int resets, int models)
    {
        Resets = Math.Clamp(Resets, 0, Math.Max(0, Count(resets) - 1));
        Models = Math.Clamp(Models, 0, Math.Max(0, Count(models) - 1));
    }
}

internal static class CreditPanel
{
    private static string Title => Text("额度与限制", "Credits & Limits");
    private static string Pending => Text("等待刷新", "Awaiting refresh");
    private static string ResetCount(long count) =>
        Text($"可重置 {count} 次", count == 1 ? "1 reset" : $"{count} resets");

    private static string Balance(CreditBalance balance) => balance switch
    {
        { Unlimited: true } => Localize("Common_Unlimited"),
        { Balance: { } value } => Strings.FormatForCulture(CultureInfo.CurrentUICulture, "Usage_CreditsRemaining", value),
        _ => Localize(balance.HasCredits ? "Common_Available" : "Common_NoneAvailable")
    };

    private static bool Expired(ResetAvailability? resets, DateTimeOffset now) =>
        resets is { Expirations.Count: > 0 } && resets.Expirations[0] <= now;

    internal static CreditLink Link(Rect box, CreditDetails credits, DateTimeOffset now, bool stale, bool enabled,
        TimeFormatPreference timeFormat = TimeFormatPreference.Automatic)
    {
        CreditLink Row(string value, string? compact = null) => new(box, Title, value, compact ?? value, enabled);
        if (stale) return Row(Text("上次读数", "Last reading"));
        if (Expired(credits.Resets, now)) return Row(Pending);
        if (credits.Resets is { Count: > 0 } resets)
        {
            string count = ResetCount(resets.Count);
            if (resets.UnknownExpiry > 0 || resets.Expirations.Count == 0) return Row(count);
            var date = resets.Expirations[0].ToLocalTime();
            var today = now.ToLocalTime().Date;
            string shortDate = (date.Date - today).Days switch
            {
                0 => TimeTextFormatter.FormatTime(date, timeFormat),
                1 => Text("明天", "tomorrow"),
                _ => CalendarDate(date)
            };
            string day = date.Date == today ? Text("今天 ", "today ") + shortDate : shortDate;
            string when = resets.Count > 1 ? Text($"最早{day}到期", $"first expires {day}")
                : Text($"{day}到期", $"expires {day}");
            string compact = resets.Count > 1 ? Text($"最早{shortDate}", $"first {shortDate}") : shortDate;
            return new(box, Title, $"{count} · {when}", count, enabled, $"{count} · {compact}");
        }
        if (credits.Balance is { } balance)
        {
            string value = Balance(balance);
            return Row($"{Localize("Usage_ChatGptCredits")} · {value}", value);
        }
        if (credits.Spending is { } spend)
        {
            string percent = QuotaRow.FormatPercent(spend.RemainingPercent);
            return Row(Text($"个人消费剩余 {percent}", $"Spend limit · {percent} left"));
        }
        int n = credits.Models.Count;
        return n == 0 ? Row(ResetCount(0)) : Row(Text($"{n} 项模型限制", n == 1 ? "1 model limit" : $"{n} model limits"));
    }

    private static string CalendarDate(DateTimeOffset local) =>
        local.ToString(Text("M月d日", "MMM d"), CultureInfo.InvariantCulture);

    internal static string DateAndTime(DateTimeOffset instant, DateTimeOffset now,
        TimeFormatPreference timeFormat = TimeFormatPreference.Automatic)
    {
        var local = instant.ToLocalTime();
        string date = local.Year == now.ToLocalTime().Year ? CalendarDate(local)
            : local.ToString(Text("yyyy年M月d日", "MMM d, yyyy"), CultureInfo.InvariantCulture);
        return $"{date} {TimeTextFormatter.FormatTime(local, timeFormat)}";
    }

    internal static PanelLayout Build(CreditDetails credits, QuotaPanel panel, DateTimeOffset now,
        CreditPages? pages = null, bool handingOff = false, bool refreshing = false, MacResetState? state = null)
    {
        var parts = new List<Part>
        {
            new Logo(new(18, 14, 26, 26)),
            new Caption(new(52, 16, 176, 23), Title, LabelStyle.Heading),
            new Control(new(232, 11, 32, 32), Text("刷新额度", "Refresh quota"), Command.Refresh,
                "arrow.clockwise", !refreshing && !handingOff && state?.Busy != true),
            new Control(new(270, 12, 66, 30), Text("返回", "Back"), Command.CreditsBack, Enabled: !handingOff)
        };
        int y = 55;
        if (panel.Warning.Length != 0)
        {
            parts.Add(new Caption(new(18, y, 316, 34), panel.Warning, LabelStyle.Warning));
            y += 42;
        }
        if (credits.Balance != null || credits.Spending != null)
        {
            y = Section(parts, y, Text("账号", "Account"));
            if (credits.Balance is { } balance)
                y = Field(parts, y, Localize("Usage_ChatGptCredits"), Balance(balance));
            if (credits.Spending is { } spend)
            {
                y = Field(parts, y, Localize("Usage_IndividualSpendLimit"),
                    Strings.FormatForCulture(CultureInfo.CurrentUICulture, "Usage_SpendLimitValue",
                        spend.Used, spend.Limit, spend.RemainingPercent));
                y = Field(parts, y, Text("消费限制重置", "Spend limit resets"),
                    spend.ResetsAt <= now ? Pending : DateAndTime(spend.ResetsAt, now, panel.TimeFormat));
            }
            y += 9;
        }

        // Build actionable rows directly from verified cards. Neither a
        // matching date nor an index into the read-only projection identifies one.
        var resets = credits.Resets;
        bool pending = Expired(resets, now);
        var selectable = !pending && !handingOff && !refreshing && state is { Ready: true, StorageError: false } &&
            ReferenceEquals(resets, state.Source?.ReadOnlyDetails?.Resets) && resets is { Count: > 0 }
            ? state.Source?.ResetSource?.ResetCredits : null;
        var cards = selectable?.Credits;
        bool byCount = selectable is not null && (cards is null || state?.Original is { CreditId: null });
        int rows = pending || resets == null ? 0 : byCount ? 1 :
            cards is { Count: > 0 } ? cards.Count + (cards.Count < resets.Count ? 1 : 0) :
            resets.Expirations.Count + (resets.NonExpiring > 0 ? 1 : 0) + (resets.UnknownExpiry > 0 ? 1 : 0);
        pages ??= new();
        pages.Clamp(rows, credits.Models.Count);
        if (resets != null)
        {
            string count = Text($"可用重置 · {resets.Count} 次", $"Available resets · {resets.Count}");
            y = Section(parts, y, pending ? Text("可用重置", "Available resets") + " · " + Pending : count,
                rows, pages.Resets, enabled: !handingOff);
            y = byCount || cards is { Count: > 0 }
                ? UseRows(parts, y, resets.Count, now, rows, pages.Resets, state!, byCount ? null : cards, panel.TimeFormat)
                : ResetRows(parts, y, resets, now, rows, pages.Resets, panel.TimeFormat);
        }
        if (state is not null && ResetText.Status(state, resets, refreshing, pending) is { } status)
        {
            parts.Add(new Caption(new(18, y, 316, 19), status, LabelStyle.Note));
            y += 20;
        }
        if (credits.Models.Count > 0)
        {
            y = Section(parts, y, Text("模型专属限制", "Model limits"),
                credits.Models.Count, pages.Models, models: true, enabled: !handingOff);
            y = ModelRows(parts, y, credits.Models, now, pages.Models, panel.TimeFormat);
        }
        parts.Add(new Rule(new(18, y, 316, 1)));
        parts.Add(new Caption(new(18, y + 13, 246, 18), panel.Sync, LabelStyle.Note));
        parts.Add(new Caption(new(268, y + 13, 66, 18), "Codex", LabelStyle.Note, true));
        return new(y + 43, parts);
    }

    private static int UseRows(List<Part> parts, int y, long count, DateTimeOffset now, int rows, int page,
        MacResetState state, IReadOnlyList<RateLimitResetCredit>? cards, TimeFormatPreference timeFormat)
    {
        int bottom = y + Math.Min(CreditPages.PageSize, rows) * 31 + 9;
        int start = page * CreditPages.PageSize;
        for (int i = start; i < Math.Min(rows, start + CreditPages.PageSize); i++, y += 31)
        {
            if (cards is not null && i >= cards.Count)
            {
                long missing = count - cards.Count;
                parts.Add(new Caption(new(18, y + 4, 316, 20),
                    Text($"另有 {missing} 次无法指定", $"{missing} more cannot be selected"), LabelStyle.Note));
                continue;
            }
            var card = cards?[i];
            var choice = state.Choice(card, i + 1);
            string name = card is null ? Text("由 Codex 选卡", "Codex chooses")
                : card.ExpiresAt is { } end ? Text($"第 {i + 1} 张 · {DateAndTime(end, now, timeFormat)} 到期",
                    $"#{i + 1} · Expires {DateAndTime(end, now, timeFormat)}")
                : Text($"第 {i + 1} 张 · 长期有效", $"#{i + 1} · Never expires");
            string action = choice?.RetryPending == true ? Text("重试…", "Retry…")
                : card is null ? Text("使用下一次重置…", "Use next reset…") : Text("使用…", "Use…");
            int width = card is null ? 156 : 78;
            parts.Add(new Caption(new(18, y + 4, 312 - width, 20), name, LabelStyle.Detail));
            parts.Add(new Control(new(334 - width, y, width, 28), action, Command.UseReset, Enabled: choice != null)
            {
                ResetChoice = choice,
                AccessibleName = $"{action} · {name}"
            });
        }
        return bottom;
    }

    private static int Section(List<Part> parts, int y, string title, int rows = 0, int page = 0,
        bool models = false, bool enabled = true)
    {
        parts.Add(new Rule(new(18, y, 316, 1)));
        int count = CreditPages.Count(rows);
        if (count <= 1)
        {
            parts.Add(new Caption(new(18, y + 11, 316, 21), title, LabelStyle.Limit));
            return y + 41;
        }
        parts.Add(new Caption(new(18, y + 11, 178, 21), title, LabelStyle.DetailValue));
        parts.Add(new Caption(new(197, y + 12, 67, 18), $"{page + 1} / {count}", LabelStyle.Note, true));
        parts.Add(new Control(new(272, y + 6, 30, 30), models ? Text("上一页模型限制", "Previous model limits")
            : Text("上一页重置卡", "Previous resets"), models ? Command.PreviousModels : Command.PreviousCredits,
            "chevron.left", enabled && page > 0));
        parts.Add(new Control(new(305, y + 6, 30, 30), models ? Text("下一页模型限制", "Next model limits")
            : Text("下一页重置卡", "Next resets"), models ? Command.NextModels : Command.NextCredits,
            "chevron.right", enabled && page + 1 < count));
        return y + 41;
    }

    private static int Field(List<Part> parts, int y, string name, string value)
    {
        parts.Add(new Caption(new(18, y, 126, 20), name, LabelStyle.Note));
        parts.Add(new Caption(new(148, y, 186, 20), value, LabelStyle.DetailValue, true));
        return y + 27;
    }

    private static int ResetRows(List<Part> parts, int y, ResetAvailability resets, DateTimeOffset now,
        int rows, int page, TimeFormatPreference timeFormat)
    {
        if (rows == 0) return y;
        int bottom = y + Math.Min(CreditPages.PageSize, rows) * 27 + 9;
        int start = page * CreditPages.PageSize;
        for (int i = start; i < Math.Min(rows, start + CreditPages.PageSize); i++)
        {
            if (i < resets.Expirations.Count)
                y = Field(parts, y, Text($"第 {i + 1} 张到期时间", $"Reset {i + 1} expires"),
                    DateAndTime(resets.Expirations[i], now, timeFormat));
            else if (i == resets.Expirations.Count && resets.NonExpiring > 0)
            {
                int count = resets.NonExpiring;
                parts.Add(new Caption(new(18, y, 316, 20),
                    Text($"{count} 次长期有效", count == 1 ? "1 reset never expires" : $"{count} resets never expire"),
                    LabelStyle.Detail));
                y += 27;
            }
            else if (i == 0)
                parts.Add(new Caption(new(18, y, 316, 20), Text("未提供到期时间", "Expiry not provided"), LabelStyle.Note));
            else
            {
                long missing = resets.UnknownExpiry;
                parts.Add(new Caption(new(18, y, 316, 20),
                    Text($"另有 {missing} 次未提供到期时间", $"{missing} more · Expiry not provided"), LabelStyle.Detail));
            }
        }
        return bottom;
    }

    private static int ModelRows(List<Part> parts, int y, IReadOnlyList<ModelLimit> models, DateTimeOffset now,
        int page, TimeFormatPreference timeFormat)
    {
        int bottom = y + Math.Min(CreditPages.PageSize, models.Count) * 64;
        int start = page * CreditPages.PageSize;
        int end = Math.Min(models.Count, start + CreditPages.PageSize);
        for (int i = start; i < end; i++)
        {
            var (name, window) = models[i];
            if (name.Length == 0) name = Text("模型", "Model");
            string period = window.WindowDurationMinutes switch
            {
                UsageWindow.FiveHourMinutes => Text("5 小时", "5-hour"),
                UsageWindow.WeeklyMinutes => Localize("Sources_Weekly"),
                >= 1440 and var minutes when minutes % 1440 == 0 => Text($"{minutes / 1440} 天", $"{minutes / 1440}-day"),
                > 0 and var minutes when minutes % 60 == 0 => Text($"{minutes / 60} 小时", $"{minutes / 60}-hour"),
                > 0 and var minutes => Text($"{minutes} 分钟", $"{minutes}-minute"),
                _ => UsageLabelLocalizer.Localize(window, CultureInfo.CurrentUICulture)
            };
            string reset = window.ResetsAt is not { } date ? Localize("Usage_ResetUnavailable")
                : date <= now ? Localize("Usage_ResetAwaitingUpdate")
                : Strings.FormatForCulture(CultureInfo.CurrentUICulture, "Usage_ResetsAt", DateAndTime(date, now, timeFormat));
            var row = new QuotaRow($"{name} · {period}", window.RemainingPercent, reset, null);
            parts.Add(new Caption(new(18, y, 198, 20), row.Name, LabelStyle.Detail));
            parts.Add(new Caption(new(218, y, 63, 20), Text("剩余", "Left"), LabelStyle.Note, true));
            parts.Add(new Caption(new(283, y, 51, 20), row.Percent, LabelStyle.DetailValue, true));
            parts.Add(new Meter(new(18, y + 25, 316, 6), row));
            parts.Add(new Caption(new(18, y + 35, 316, 18), reset, LabelStyle.Note));
            y += 64;
        }
        return bottom;
    }
}
