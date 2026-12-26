using StellaTide.Application;
using StellaTide.Application.Updates;
using StellaTide.Domain;
using StellaTide.Mac.Infrastructure.AppKit;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal enum Command
{
    Refresh = 1, Settings, ChooseCli, Automatic, Export, Quit,
    GeneralSettings, EnableLogin, DisableLogin, LoginSettings, CheckUpdates, CheckOnLaunch, Download, CancelDownload,
    RestartUpdate, ShowInFinder, BrowserDownload,
    ActivitySettings, ActivityBack, CheckActivity, ToggleActivity, PreviewHooks, PreviewRemoval,
    ApplyHooks, CancelHooks, PreviousSessions, NextSessions, PluginSettings,
    Credits, CreditsBack, PreviousCredits, NextCredits, PreviousModels, NextModels,
    UseReset, UsageSettings, ToggleAutoReset
}

internal enum LabelStyle { Heading, Plan, Limit, Value, Note, Positive, Negative, Warning, Path, Hint, Progress, Session, Detail, DetailValue }
internal enum ChannelAction { Anonymous = 1, Personal, Replace, Remove }

internal abstract record Part(Rect Bounds);
internal sealed record ChannelPicker(Rect Box, bool Personal, bool HasToken, bool Enabled) : Part(Box);
internal sealed record Caption(Rect Box, string Value, LabelStyle Style, bool Right = false) : Part(Box);
internal sealed record Control(Rect Box, string Name, Command Action, string? Symbol = null,
    bool Enabled = true, bool? Checked = null, bool Badge = false) : Part(Box)
{
    internal ManualResetChoice? ResetChoice { get; init; }
    internal AutoResetState? AutoReset { get; init; }
    internal string? AccessibleName { get; init; }
}
internal sealed record PluginSwitch(Rect Box, int Id, string Name, bool Checked, bool Enabled) : Part(Box);
internal sealed record CreditLink(Rect Box, string Title, string Value, string ShortValue, bool Enabled,
    string? CompactDate = null) : Part(Box);
internal sealed record ScrollText(Rect Box, string Text) : Part(Box);
internal sealed record SessionDot(Rect Box, CodexTurnStatus Status) : Part(Box);
internal sealed record Rule(Rect Box) : Part(Box);
internal sealed record Logo(Rect Box) : Part(Box);

internal sealed record Meter(Rect Box, QuotaRow Row) : Part(Box)
{
    internal const double StripeSpacing = 4;

    internal (double Solid, double Striped) Widths
    {
        get
        {
            double actual = Bounds.Width * Row.Remaining / 100;
            if (Row.Pace is not { } pace) return (actual, 0);
            double reference = Bounds.Width * pace / 100;
            double gap = Math.Abs(actual - reference);
            // A clipped diagonal looks like a nick in the fill. Keep small
            // differences in the margin label and fill to the actual balance.
            return gap < 2 * StripeSpacing ? (actual, 0) : (Math.Min(actual, reference), gap);
        }
    }
}

// All dimensions are points from the top left. The native renderer converts to
// AppKit coordinates once the number of available quota windows is known.
internal sealed record PanelLayout(int Height, List<Part> Parts)
{
    internal const int Width = 352;
    private const int Inset = 18;
    private const int Inner = Width - Inset * 2;
    private const int FooterHeight = 43;
    private const int SessionHeaderHeight = 40;
    private const int SessionRowHeight = 43;
    private const int TokenHeight = 184;
    private const int CreditHeight = 36;

    // At a page boundary the button just pressed becomes unavailable. Keep
    // keyboard navigation within that section, or return to the nearest exit.
    internal int FocusIndex(Command requested)
    {
        int Find(Command action) => Parts.FindIndex(part =>
            part is Control { Enabled: true } button && button.Action == action ||
            part is CreditLink { Enabled: true } && action == Command.Credits);

        int index = Find(requested);
        if (index >= 0) return index;
        index = requested switch
        {
            Command.Credits => Find(Command.Refresh),
            Command.PreviousCredits => Find(Command.NextCredits),
            Command.NextCredits => Find(Command.PreviousCredits),
            Command.PreviousModels => Find(Command.NextModels),
            Command.NextModels => Find(Command.PreviousModels),
            _ => -1
        };
        return index >= 0 ? index : Find(requested == Command.Credits ? Command.Settings : Command.CreditsBack);
    }

    internal bool CanUpdateInPlace(PanelLayout previous)
    {
        if (Height != previous.Height || Parts.Count != previous.Parts.Count) return false;
        for (int i = 0; i < Parts.Count; i++)
        {
            if (Parts[i] == previous.Parts[i]) continue;
            if (Parts[i].Bounds == previous.Parts[i].Bounds &&
                (Parts[i], previous.Parts[i]) is (Meter, Meter) or (TokenPanel, TokenPanel) or (CreditLink, CreditLink)) continue;
            if (Parts[i] is Control { Action: Command.Refresh } refresh && previous.Parts[i] is Control oldRefresh &&
                refresh == oldRefresh with { Enabled = refresh.Enabled }) continue;
            if (Parts[i] is Control { Action: Command.Credits } entry && previous.Parts[i] is Control oldEntry &&
                entry == oldEntry with { Name = entry.Name, Enabled = entry.Enabled }) continue;
            if (Parts[i] is PluginSwitch toggle && previous.Parts[i] is PluginSwitch prior &&
                toggle == prior with { Checked = toggle.Checked }) continue;
            if (Parts[i] is GeneralPicker picker && previous.Parts[i] is GeneralPicker oldPicker &&
                picker == oldPicker with { Choices = picker.Choices } &&
                picker.Choices.AsSpan().SequenceEqual(oldPicker.Choices)) continue;
            if (Parts[i] is not Caption label || previous.Parts[i] is not Caption old ||
                label.Bounds != old.Bounds || label.Style != old.Style || label.Right != old.Right)
                return false;
        }
        return true;
    }

    internal static PanelLayout Build(QuotaPanel panel, Reading reading, bool settings,
        string? executable, bool manual, UpdateState? update = null, bool checkOnLaunch = true,
        MacActivityState? activity = null, Func<int, SessionPage?>? sessions = null,
        (TokenHistory History, TokenSelection Selection)? tokens = null,
        CreditDetails? credits = null, DateTimeOffset? now = null, int availableHeight = 600)
    {
        var parts = new List<Part>
        {
            new Logo(new(Inset, 14, 26, 26)),
            new Caption(new(52, 16, settings ? 110 : Program.Chinese ? 41 : 90, 23), settings ? Text("设置", "Settings") :
                Text("星汐", "StellaTide"), LabelStyle.Heading)
        };
        if (settings)
        {
            parts.Add(new Control(new(171, 12, 87, 30), Localize("Settings_TabPlugins"), Command.PluginSettings,
                Enabled: update?.HandingOff != true));
            parts.Add(new Control(new(261, 12, 76, 30), Text("完成", "Done"), Command.Settings));
            return Settings(parts, panel, reading, executable, manual, update ?? new(), checkOnLaunch, activity ?? new());
        }

        if (panel.Plan.Length != 0)
        {
            parts.Add(new Caption(new(Program.Chinese ? 94 : 143, 17, 81, 20), panel.Plan, LabelStyle.Plan));
        }
        parts.Add(new Control(new(271, 11, 32, 32), tokens == null ? Text("刷新额度", "Refresh quota")
            : Text("刷新额度和 Token 活动", "Refresh quota and token activity"),
            Command.Refresh, "arrow.clockwise", !reading.Refreshing && update?.HandingOff != true));
        bool available = update?.Release != null;
        parts.Add(new Control(new(304, 11, 32, 32), available
            ? Text("设置，有可用更新", "Settings, update available") : Text("设置", "Settings"),
            Command.Settings, "gearshape", Badge: available));

        int y = 55;
        if (panel.Warning.Length != 0)
        {
            parts.Add(new Caption(new(Inset, y, Inner, 34), panel.Warning, LabelStyle.Warning));
            y += 42;
        }
        if (panel.Rows is { } rows) y = Overview(parts, y, rows, panel.Warning.Length == 0);
        int budget = Math.Min(600, availableHeight);
        if (credits != null)
        {
            var link = CreditPanel.Link(new(Inset, y + 2, Inner, CreditHeight - 4), credits,
                now ?? DateTimeOffset.Now, panel.Warning.Length != 0, update?.HandingOff != true, panel.TimeFormat);
            int reserve = sessions != null && activity?.Sessions.Count != 0 ? SessionHeaderHeight + SessionRowHeight : 0;
            // A short screen must still leave space for the first waiting session.
            if (y + CreditHeight + (tokens == null ? 0 : TokenHeight) + reserve + FooterHeight > budget)
            {
                parts.Add(new Control(new(238, 11, 32, 32), $"{link.Title} · {link.Value}",
                    Command.Credits, "creditcard", link.Enabled));
            }
            else
            {
                parts.Add(new Rule(new(Inset, y, Inner, 1)));
                parts.Add(link);
                y += CreditHeight;
            }
        }
        if (tokens is { } section)
        {
            parts.Add(new Rule(new(Inset, y, Inner, 1)));
            parts.Add(new TokenPanel(new(Inset, y + 1, Inner, TokenHeight - 1), section.History, section.Selection));
            y += TokenHeight;
        }
        // Request titles only after computing the number of rows that actually fit.
        int capacity = Math.Clamp((budget - y - FooterHeight - SessionHeaderHeight) / SessionRowHeight,
            1, MacSessionList.MaxPageSize);
        if (sessions?.Invoke(capacity) is { } page) y = SessionRows(parts, y, page, update?.HandingOff != true);
        parts.Add(new Rule(new(Inset, y, Inner, 1)));
        parts.Add(new Caption(new(Inset, y + 13, 180, 18), panel.Sync, LabelStyle.Note));
        parts.Add(new Caption(new(212, y + 13, 80, 18), "Codex", LabelStyle.Note, true));
        parts.Add(new Control(new(302, y + 6, 34, 30), Text("退出星汐", "Quit StellaTide"), Command.Quit, "power",
            Enabled: update?.HandingOff != true));
        return new(y + FooterHeight, parts);
    }

    private static int Overview(List<Part> parts, int y, QuotaRow[] rows, bool showLoading)
    {
        if (rows.Length == 0 && showLoading)
        {
            parts.Add(new Caption(new(Inset, y + 3, Inner, 21),
                Text("正在读取 Codex 额度…", "Checking Codex quota…"), LabelStyle.Note));
            y += 40;
        }
        foreach (var row in rows)
        {
            parts.Add(new Caption(new(Inset, y + 2, 166, 22), row.Name, LabelStyle.Limit));
            parts.Add(new Caption(new(190, y + 4, 76, 18), Text("剩余", "Remaining"), LabelStyle.Note, true));
            parts.Add(new Caption(new(267, y - 1, 67, 25), row.Percent, LabelStyle.Value, true));
            parts.Add(new Meter(new(Inset, y + 29, Inner, 7), row));
            parts.Add(new Caption(new(Inset, y + 43, row.Pace.HasValue ? 214 : Inner, 18), row.Reset, LabelStyle.Note));
            if (row.Pace is { } pace)
            {
                parts.Add(new Caption(new(233, y + 43, 101, 18), row.Margin,
                    row.Remaining >= pace ? LabelStyle.Positive : LabelStyle.Negative, true));
            }
            y += 76;
        }

        return y;
    }

    private static int SessionRows(List<Part> parts, int y, SessionPage page, bool enabled)
    {
        parts.Add(new Rule(new(Inset, y, Inner, 1)));
        parts.Add(new Caption(new(Inset, y + 9, 178, 21),
            Text($"会话 · {page.Total}", $"Sessions · {page.Total}"), LabelStyle.Limit));
        if (page.Count > 1)
        {
            parts.Add(new Caption(new(197, y + 11, 67, 18), $"{page.Index + 1} / {page.Count}", LabelStyle.Note, true));
            parts.Add(new Control(new(272, y + 4, 30, 30), Text("上一页", "Previous page"),
                Command.PreviousSessions, "chevron.left", enabled && page.Index > 0));
            parts.Add(new Control(new(305, y + 4, 30, 30), Text("下一页", "Next page"),
                Command.NextSessions, "chevron.right", enabled && page.Index + 1 < page.Count));
        }
        y += SessionHeaderHeight - 3;
        foreach (var row in page.Rows)
        {
            parts.Add(new SessionDot(new(Inset + 1, y + 6, 8, 8), row.Status));
            parts.Add(new Caption(new(36, y, 298, 19), row.Details.Title, LabelStyle.Session));
            parts.Add(new Caption(new(36, y + 19, 298, 18), $"{row.Details.Source} · {row.Details.Status}", LabelStyle.Note));
            y += SessionRowHeight;
        }
        return y + 3;
    }

    private static PanelLayout Settings(List<Part> parts, QuotaPanel panel, Reading reading, string? executable, bool manual,
        UpdateState update, bool checkOnLaunch, MacActivityState activity)
    {
        parts.Add(new Rule(new(Inset, 53, Inner, 1)));
        parts.Add(new Caption(new(Inset, 68, 204, 21), GeneralSettingsPanel.ModeTitle(panel.Selected,
            panel.Options.Length > 2), LabelStyle.Limit));
        parts.Add(new Control(new(226, 62, 112, 30), Localize("Settings_TabGeneral"),
            Command.GeneralSettings, Enabled: !update.HandingOff));
        const int y = 101;
        parts.Add(new Rule(new(Inset, y, Inner, 1)));
        parts.Add(new Caption(new(Inset, y + 13, Inner, 21),
            ("Codex CLI " + reading.Report?.CliVersion).TrimEnd(), LabelStyle.Limit));
        parts.Add(new Caption(new(Inset, y + 39, Inner, 19), executable ??
            (reading.Refreshing ? Text("正在查找…", "Locating…") : Text("未找到可执行文件", "Executable not found")),
            LabelStyle.Path));
        parts.Add(new Control(new(14, y + 64, 162, 30), Text("选择 Codex…", "Choose Codex…"), Command.ChooseCli,
            Enabled: !reading.Refreshing && !update.HandingOff));
        parts.Add(new Control(new(176, y + 64, 162, 30), Text("恢复自动查找", "Use automatic path"), Command.Automatic,
            Enabled: manual && !reading.Refreshing && !update.HandingOff));
        parts.Add(new Rule(new(Inset, y + 106, Inner, 1)));
        var status = reading.Refreshing ? panel.Sync :
            reading.Report is { } report ? $"{report.Stage}.{report.Result}" :
            reading.Error is { } error ? $"Request.{error}" : panel.Sync;
        parts.Add(new Caption(new(Inset, y + 123, 170, 18), status, LabelStyle.Note));
        parts.Add(new Control(new(190, y + 117, 148, 30), Text("导出诊断…", "Export report…"), Command.Export,
            Enabled: reading.Report != null && !reading.Refreshing && !update.HandingOff));
        ActivitySetupPanel.AddEntry(parts, y + 152, activity, update.HandingOff);
        return SoftwareUpdate(parts, y + 192, update, checkOnLaunch, panel.TimeFormat);
    }

    private static PanelLayout SoftwareUpdate(List<Part> parts, int y, UpdateState update, bool checkOnLaunch,
        TimeFormatPreference timeFormat)
    {
        parts.Add(new Rule(new(Inset, y, Inner, 1)));
        parts.Add(new Caption(new(Inset, y + 13, 170, 21),
            Text("软件更新", "Software update") + $" · {Program.VersionNumber}", LabelStyle.Limit));
        var action = new Rect(190, y + 7, 148, 30);
        parts.Add(update.Stage switch
        {
            UpdateStage.Downloaded when update.Issue is InstallIssue.Location or InstallIssue.Translocated =>
                new Control(action, Text("校验并在访达显示", "Verify & Reveal"), Command.ShowInFinder),
            UpdateStage.Downloaded => new Control(action, Text("重启并更新", "Restart & Update"), Command.RestartUpdate),
            UpdateStage.VerifyingPackage =>
                new Control(action, Text("正在校验…", "Verifying…"), Command.ShowInFinder, Enabled: false),
            UpdateStage.Installing or UpdateStage.Installed =>
                new Control(action, Text("正在更新…", "Updating…"), Command.RestartUpdate, Enabled: false),
            UpdateStage.ManualInstall or UpdateStage.RecoveryRequired =>
                new Control(action, Text("在访达中显示", "Show in Finder"), Command.ShowInFinder),
            UpdateStage.VerifyingToken => new Control(action, Text("正在验证…", "Verifying…"), Command.CheckUpdates, Enabled: false),
            UpdateStage.RemovingToken => new Control(action, Text("正在移除…", "Removing…"), Command.CheckUpdates, Enabled: false),
            _ => new Control(action,
                update.Stage == UpdateStage.Checking ? Text("正在检查…", "Checking…") : Text("检查更新", "Check now"),
                Command.CheckUpdates, Enabled: update.Stage is not (UpdateStage.Checking or UpdateStage.Downloading))
        });
        parts.Add(new Control(new(Inset, y + 40, 130, 24),
            Text("启动时检查", "Check at launch"), Command.CheckOnLaunch,
            Enabled: !update.HandingOff, Checked: checkOnLaunch));
        parts.Add(new ChannelPicker(new(154, y + 37, 183, 30),
            update.Access.Preferred == UpdateChannel.GitHubPersonal, update.Access.HasToken, update.CanChangeChannel));
        y += 72;

        var (message, warn) = ChannelMessage(update, timeFormat);
        if (message.Length > 0)
        {
            var height = warn ? 35 : 18;
            parts.Add(new Caption(new(Inset, y, Inner, height), message, warn ? LabelStyle.Warning : LabelStyle.Hint));
            y += height + 5;
        }

        string status = update.Stage switch
        {
            UpdateStage.Current => Text("暂无更新的 Mac 试用版。", "No newer Mac preview available."),
            UpdateStage.NetworkError when update.Release is { } failed =>
                Text($"{failed.Version} 版 ZIP 下载失败。请重试或用浏览器从 GitHub 下载后手动安装。",
                    $"Could not download {failed.Version}. Retry or use your browser to install manually."),
            UpdateStage.NetworkError => Text("连接 GitHub 失败，请检查网络后重试。", "Cannot reach GitHub. Check your connection and retry."),
            UpdateStage.RateLimited => RateLimit(update.RetryAt, timeFormat),
            UpdateStage.Denied => Text("GitHub 拒绝了查询，请检查访问权限。", "GitHub denied the request. Check access permissions."),
            UpdateStage.InvalidRelease => Text("无法核实 Mac 试用版信息，请稍后重试。", "Could not verify the Mac preview. Try again later."),
            UpdateStage.VerificationFailed => Text("更新包校验失败。请重新下载或检查更新。", "Verification failed. Retry the download or check for updates."),
            UpdateStage.SaveFailed => Text("无法安全保存 ZIP。请检查下载文件夹权限和可用空间。", "Could not save the ZIP safely. Check Downloads access and free space."),
            UpdateStage.Downloaded when update.Issue == InstallIssue.Translocated =>
                Text("星汐在系统隔离目录中运行。请在访达中手动替换应用。", "Running in an isolated location. Replace the app in Finder."),
            UpdateStage.Downloaded when update.Issue == InstallIssue.Location =>
                Text("当前位置无法直接更新。请在访达中手动替换应用。", "This location can't be updated. Replace the app in Finder."),
            UpdateStage.Downloaded => Text($"已校验 {update.Release?.Version} 版 ZIP。准备好后再重启星汐。",
                $"ZIP verified. Restart StellaTide when ready to install {update.Release?.Version}."),
            UpdateStage.Installing => Text("正在启动新版，请留意 macOS 的确认提示。", "Starting the new version. Watch for a macOS prompt."),
            UpdateStage.ManualInstall when update.Issue == InstallIssue.Launch =>
                Text("新版未能启动，已恢复原版。可在访达中手动更新。", "The new app did not start. The previous version is back. Update in Finder."),
            UpdateStage.ManualInstall when update.Issue == InstallIssue.LaunchTimeout =>
                Text("等待系统启动新版超时，已恢复原版。请在访达中更新。",
                    "Launch timed out. Previous app restored. Update in Finder."),
            UpdateStage.ManualInstall when update.Issue == InstallIssue.Connection =>
                Text("新版未完成连接，已恢复原版。请在访达中更新。",
                    "Connection failed. Previous app restored. Update in Finder."),
            UpdateStage.ManualInstall when update.Issue == InstallIssue.Identity =>
                Text("新版位置或身份核验失败，已恢复原版。请在访达中更新。",
                    "App identity mismatch. Previous app restored. Update in Finder."),
            UpdateStage.ManualInstall when update.Issue == InstallIssue.Translocated =>
                Text("星汐在系统隔离目录中运行。请退出星汐，解压 ZIP 后替换「应用程序」中的原版。",
                    "Running in isolation. Quit, unzip and replace the app in Applications."),
            UpdateStage.ManualInstall when update.Issue == InstallIssue.Location =>
                Text("当前安装位置无法直接更新。请在访达中解压 ZIP 并手动替换。", "Cannot update in this location. Unzip and replace the app in Finder."),
            UpdateStage.ManualInstall => Text("无法直接更新。请在访达中解压 ZIP 并手动替换。", "Automatic replacement failed. Unzip and replace the app in Finder."),
            UpdateStage.RecoveryRequired => Text("无法确认原版是否已恢复。请保留并检查访达中的备份目录。", "Could not confirm recovery. Keep and inspect the backup folder in Finder."),
            _ => string.Empty
        };
        if (status.Length != 0)
        {
            bool error = update.Stage is not (UpdateStage.Current or UpdateStage.Downloaded or UpdateStage.Installing)
                || update.Stage == UpdateStage.Downloaded && update.Issue != InstallIssue.None;
            int height = update.Stage == UpdateStage.Current ? 18 : 35;
            parts.Add(new Caption(new(Inset, y, Inner, height), status, error ? LabelStyle.Warning : LabelStyle.Hint));
            y += height + 5;
        }
        if (update.Release is { } release && update.Stage is UpdateStage.Available or UpdateStage.Downloading
            or UpdateStage.VerificationFailed or UpdateStage.NetworkError or UpdateStage.SaveFailed)
        {
            var button = new Rect(204, y, 134, 30);
            if (update.Stage == UpdateStage.NetworkError)
            {
                parts.Add(new Control(new(Inset, y, 174, 30), Text("用浏览器下载", "Use browser"), Command.BrowserDownload));
                parts.Add(new Control(button, Text("重试下载", "Retry download"), Command.Download));
            }
            else
            {
                bool downloading = update.Stage == UpdateStage.Downloading;
                string detail = downloading ? DownloadProgress(update)
                    : $"{Text("新版", "Preview")} {release.Version} · {release.Size / 1048576d:0.#} MiB";
                parts.Add(new Caption(new(Inset, y + 6, 184, 19), detail, downloading ? LabelStyle.Progress : LabelStyle.Plan));
                parts.Add(downloading
                    ? new Control(button, Text("取消下载", "Cancel"), Command.CancelDownload)
                    : new Control(button, Text("下载 ZIP", "Download ZIP"), Command.Download));
            }
            y += 34;
        }
        if (update.Release is { } version && Text(version.ChineseNotes, version.EnglishNotes) is { Length: > 0 } notes)
        {
            // Bound long notes separately from the outer small-screen viewport.
            var height = Math.Min(78, 600 - y - 15);
            parts.Add(new ScrollText(new(Inset, y + 3, Inner, height), notes));
            y += height + 3;
        }
        return new(y + 12, parts);
    }

    private static string RateLimit(DateTimeOffset? retryAt, TimeFormatPreference timeFormat)
    {
        if (retryAt is null)
            return Text("GitHub 暂时限制了访问，请稍后重试。", "GitHub limited access. Try again later.");
        var time = TimeTextFormatter.FormatTimeWithSeconds(retryAt.Value.ToLocalTime(), timeFormat);
        return Text($"GitHub 已限流，请在 {time} 后重试。", $"GitHub rate limit reached. Retry after {time}.");
    }

    private static (string Message, bool Warn) ChannelMessage(UpdateState update, TimeFormatPreference timeFormat)
    {
        if (update.Stage is UpdateStage.VerifyingToken or UpdateStage.RemovingToken) return ("", false);
        if (update.ChannelProblem is { } problem)
        {
            var message = problem.Failure switch
            {
                UpdateQueryFailure.InvalidToken => Text("令牌无效，请核对后重试。", "Invalid token. Check it and try again."),
                UpdateQueryFailure.Unverified => Text("无法确认个人配额，请检查代理。", "Could not verify personal access. Check your proxy."),
                UpdateQueryFailure.Denied => Text("GitHub 拒绝访问，请检查令牌权限。", "Access denied. Check token permissions."),
                UpdateQueryFailure.RateLimited => RateLimit(problem.RetryAt, timeFormat),
                UpdateQueryFailure.SaveFailed => Text("更新钥匙串失败，请检查授权。", "Could not change the token. Check Keychain access."),
                _ => Text("暂时无法验证令牌，请稍后重试。", "Could not verify the token. Try again later.")
            };
            return (message + (update.Access.HasToken ? Text("已保留原令牌。", " Previous token kept.") : ""), true);
        }
        return update.Access switch
        {
            { Fallback: UpdateQueryFailure.Unreadable } => (Text("钥匙串不可用，已尝试匿名查询。点「检查更新」可重新授权。",
                "Keychain unavailable. Tried anonymous access. Use Check now to allow access."), true),
            { Fallback: UpdateQueryFailure.InvalidToken } => (Text("令牌已失效，本次改用匿名查询。请更换令牌。",
                "Token invalid. Tried anonymous access. Replace your token."), true),
            { Fallback: UpdateQueryFailure.Unverified } => (Text("无法确认个人配额，本次改用匿名查询。请检查代理。",
                "Personal access unconfirmed. Tried anonymous access. Check your proxy."), true),
            { Verified: true } when update.Quota is { } q => (Text($"GitHub 个人配额剩余 {q.Remaining} / {q.Limit}",
                $"GitHub API remaining: {q.Remaining} / {q.Limit}"), false),
            { Verified: true } => (Text("已验证 GitHub 个人令牌。", "GitHub token verified."), false),
            { HasToken: true, Preferred: UpdateChannel.GitHubAnonymous } =>
                (Text("已切换为匿名查询，令牌仍保留在钥匙串中。", "Anonymous checks. Token kept in Keychain."), false),
            _ => ("", false)
        };
    }

    private static string DownloadProgress(UpdateState update)
    {
        if (update.Reconnecting) return update.Percent is > 0
            ? Text($"正在重连… 已下载 {update.Percent}%", $"Reconnecting… {update.Percent}%")
            : Text("正在重新连接…", "Reconnecting…");
        return update.Percent switch
        {
            null => Text("正在连接下载服务器…", "Connecting…"),
            0 => Text("正在下载 <1%", "Downloading <1%"),
            100 => Text("正在校验…", "Verifying…"),
            _ => $"{Text("正在下载", "Downloading")} {update.Percent}%"
        };
    }
}
