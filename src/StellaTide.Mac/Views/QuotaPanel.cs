using System.Globalization;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.MacCheck;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal static class MacText
{
    internal static string Text(string zh, string en) => Program.Chinese ? zh : en;
    internal static string Localize(string key) => Strings.GetForCulture(key, CultureInfo.CurrentUICulture);
}

// These values belong to the Mac preference only. Resolve the displayed window
// against the live response without replacing a preference when accounts change.
internal enum MenuMode { FiveHours = 0, Weekly = 1, Lowest = 2, Icon = 3 }

internal sealed record Reading(UsageSnapshot? Snapshot = null, CheckReport? Report = null,
    bool Refreshing = true, CheckResult? Error = null)
{
    internal bool Failed => Error.HasValue;

    // A new scope invalidates queued history even when a CLI change or a
    // sign-out and sign-in is coalesced into a single AppKit render.
    internal object? AccountScope { get; private init; } = Snapshot is null ? null : new object();

    internal Reading Success(UsageSnapshot snapshot, CheckReport? report) =>
        this with
        {
            Snapshot = snapshot, Report = report, Refreshing = false, Error = null,
            // A client without account IDs can still provide history. Two
            // unidentified reads cannot establish that the same user is active.
            AccountScope = snapshot.RateLimits.AccountKey is { } key && Snapshot?.RateLimits.AccountKey == key
                ? AccountScope : new object()
        };

    internal Reading Failure(CheckReport? report, UsageRefreshError? error = null)
    {
        // The monitor can cancel a read before the probe publishes its report.
        // Never export a previous attempt as evidence of the current failure.
        if (error?.ResourceKey == "Error_ResponseTimeout")
            return this with { Report = null, Refreshing = false, Error = CheckResult.TimedOut };
        if (report?.Result == CheckResult.Ready || ReferenceEquals(report, Report)) report = null;

        // Keep a last-known value during a transient outage. A different CLI,
        // sign-out or an account without general quota invalidates it.
        bool transient = report?.Result is CheckResult.Network or CheckResult.TimedOut or
            CheckResult.Throttled or CheckResult.Disconnected;
        return transient
            ? this with { Report = report, Refreshing = false, Error = report!.Result }
            : new(null, report, Refreshing: false, report?.Result ?? CheckResult.InvalidReply);
    }
}

internal sealed record QuotaRow(string Name, double Remaining, string Reset, WeeklyUsage? Weekly)
{
    internal MenuMode? Mode { get; init; }
    internal string Percent => FormatPercent(Remaining);

    internal double? Pace => Weekly?.ReferenceRemainingPercent;

    internal string Margin => Weekly is { } weekly
        ? Strings.Format("Usage_WeeklyMargin", weekly.Margin)
        : string.Empty;

    internal static string FormatPercent(double value) =>
        Math.Round(value).ToString("0", CultureInfo.InvariantCulture) + "%";

    internal static string NameFor(UsageWindow window) => window.WindowDurationMinutes switch
    {
        UsageWindow.FiveHourMinutes => Text("5 小时额度", "5-hour quota"),
        UsageWindow.WeeklyMinutes => Text("每周额度", "Weekly quota"),
        _ => UsageLabelLocalizer.Localize(window, CultureInfo.CurrentUICulture)
    };

    internal static QuotaRow From(UsageWindow window, DateTimeOffset now,
        TimeFormatPreference timeFormat = TimeFormatPreference.Automatic)
    {
        string reset = window.ResetsAt is { } whenReset
            ? UsageTextFormatter.FormatReset(whenReset.ToLocalTime(), now, timeFormat, preciseCountdown: true)
            : Strings.Get("Usage_ResetUnavailable");
        return new(NameFor(window), window.RemainingPercent, reset, WeeklyUsage.From(window, now))
        {
            Mode = DisplayedUsageSelector.FixedPreference(window) switch
            {
                DisplayedLimitPreference.FiveHour => MenuMode.FiveHours,
                DisplayedLimitPreference.Weekly => MenuMode.Weekly,
                _ => null
            }
        };
    }
}

// Null rows omit the overview. An empty array means it is waiting for quota.
internal sealed record QuotaPanel(
    string Title, string Tooltip, string Plan, string Sync, string Warning,
    QuotaRow[]? Rows, MenuMode Selected, MenuMode[] Options, TimeFormatPreference TimeFormat = TimeFormatPreference.Automatic)
{
    internal string Fallback { get; init; } = "";

    internal static DisplayedLimitPreference Window(MenuMode mode) => mode switch
    {
        MenuMode.Weekly => DisplayedLimitPreference.Weekly,
        MenuMode.Lowest => DisplayedLimitPreference.MostConstrained,
        _ => DisplayedLimitPreference.FiveHour
    };

    internal static QuotaPanel From(Reading reading, MenuMode mode, QuotaRow[]? overview = null,
        TimeFormatPreference timeFormat = TimeFormatPreference.Automatic)
    {
        var snapshot = reading.Snapshot;
        var choice = DisplayedUsageSelector.Resolve(snapshot, Window(mode));
        var options = new List<MenuMode>(4);
        if (choice.HasFiveHour) options.Add(MenuMode.FiveHours);
        if (choice.HasWeekly) options.Add(MenuMode.Weekly);
        if (choice.WindowCount > 1 || options.Count == 0) options.Add(MenuMode.Lowest);
        options.Add(MenuMode.Icon);

        var selected = mode == MenuMode.Icon ? MenuMode.Icon : choice.Effective switch
        {
            DisplayedLimitPreference.FiveHour when choice.HasFiveHour => MenuMode.FiveHours,
            DisplayedLimitPreference.Weekly when choice.HasWeekly => MenuMode.Weekly,
            DisplayedLimitPreference.MostConstrained when options.Contains(MenuMode.Lowest) => MenuMode.Lowest,
            _ => options[0]
        };
        var displayed = choice.Window;
        string value = displayed is null ? "--%" : QuotaRow.FormatPercent(displayed.RemainingPercent);
        string warning = reading.Error is { } error ? Problem(error) :
            snapshot?.RateLimits.HasMalformedWindows == true ? Localize("Warning_PartialQuota") : string.Empty;
        string sync = reading.Refreshing ? Text("正在刷新…", "Refreshing…")
            : snapshot is null ? Text("尚未更新", "No reading")
            : (reading.Failed ? Text("上次成功 ", "Last success ") : Text("更新于 ", "Updated "))
                + TimeTextFormatter.FormatTime(snapshot.FetchedAt.ToLocalTime(), timeFormat);
        string summary = displayed is null ? sync :
            QuotaRow.NameFor(displayed) + Text("剩余 ", " left ") + value;
        return new(mode == MenuMode.Icon ? string.Empty : value + (reading.Failed ? " !" : string.Empty),
            "StellaTide · " + summary + (warning.Length == 0 ? "" : "\n" + warning),
            PlanLabel(snapshot?.RateLimits.PlanType), sync, warning, overview, selected, [.. options], timeFormat)
        {
            Fallback = displayed != null && mode != MenuMode.Icon && selected != mode
                ? UsageLabelLocalizer.Fallback(displayed, CultureInfo.CurrentUICulture) : ""
        };
    }

    private static string PlanLabel(string? plan) => plan?.Trim().ToLowerInvariant() switch
    {
        "pro" => "Pro", "plus" => "Plus", "go" => "Go", "free" => "Free", "team" => "Team",
        "business" => "Business", "enterprise" => "Enterprise", "edu" => "Edu",
        _ => string.Empty
    };

    internal static string Problem(CheckResult result) => result switch
    {
        CheckResult.Missing => Text("未找到 Codex。请在设置中选择 CLI。", "Codex not found. Choose the CLI in Settings."),
        CheckResult.InvalidOverride or CheckResult.LaunchFailed or CheckResult.Disconnected =>
            Text("无法启动 Codex。请检查 CLI 路径和 Node 环境。", "Check the CLI path and Node installation."),
        CheckResult.SignIn => Text("请在 Codex 登录后刷新。", "Sign in to Codex, then refresh."),
        CheckResult.TimedOut => Text("查询超时，请稍后刷新。", "Request timed out. Try refreshing later."),
        CheckResult.Network => Text("连接失败，请检查网络后刷新。", "Check your connection, then refresh."),
        CheckResult.Throttled => Text("请求频繁，请稍后再试。", "Too many requests. Try again later."),
        CheckResult.Unsupported => Text("请更新 Codex CLI 后重试。", "Update the Codex CLI and try again."),
        CheckResult.NoGeneralQuota => Text("已连接，当前账号未返回通用额度。", "Connected. No general quota available."),
        _ => Text("未能获取额度，可在设置中查看诊断。", "Quota unavailable. See diagnostics in Settings.")
    };
}
