using StellaTide.Application;
using StellaTide.Mac.Infrastructure.AppKit;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal enum Command
{
    Refresh = 1, Settings, ChooseCli, Automatic, Export, Quit,
    FiveHours, Weekly, Lowest, Icon, CheckUpdates, CheckOnLaunch, Download, CancelDownload,
    RestartUpdate, ShowInFinder, BrowserDownload,
    ActivitySettings, ActivityBack, CheckActivity, ToggleActivity, PreviewHooks, PreviewRemoval,
    ApplyHooks, CancelHooks, PreviousSessions, NextSessions
}

internal enum LabelStyle { Heading, Plan, Limit, Value, Note, Positive, Negative, Warning, Path, Hint, Progress, Session }

internal abstract record Part(Rect Bounds);
internal sealed record Caption(Rect Box, string Value, LabelStyle Style, bool Right = false) : Part(Box);
internal sealed record Control(Rect Box, string Name, Command Action, string? Symbol = null,
    bool Enabled = true, bool? Checked = null, bool Badge = false) : Part(Box);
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

    internal bool CanUpdateCaptions(PanelLayout previous)
    {
        if (Height != previous.Height || Parts.Count != previous.Parts.Count) return false;
        for (int i = 0; i < Parts.Count; i++)
        {
            if (Parts[i] == previous.Parts[i]) continue;
            if (Parts[i] is not Caption label || previous.Parts[i] is not Caption old ||
                label.Bounds != old.Bounds || label.Style != old.Style || label.Right != old.Right)
                return false;
        }
        return true;
    }

    internal static PanelLayout Build(QuotaPanel panel, Reading reading, bool settings,
        string? executable, bool manual, UpdateState? update = null, bool checkOnLaunch = true,
        MacActivityState? activity = null, SessionPage? sessions = null)
    {
        var parts = new List<Part>
        {
            new Logo(new(Inset, 14, 26, 26)),
            new Caption(new(52, 16, settings ? 192 : Program.Chinese ? 41 : 90, 23), settings ? Text("菜单栏设置", "Menu bar settings") :
                Text("星汐", "StellaTide"), LabelStyle.Heading)
        };
        if (settings)
        {
            parts.Add(new Control(new(261, 12, 76, 30), Text("完成", "Done"), Command.Settings));
            return Settings(parts, panel, reading, executable, manual, update ?? new(), checkOnLaunch, activity ?? new());
        }

        if (panel.Plan.Length != 0)
        {
            parts.Add(new Caption(new(Program.Chinese ? 94 : 143, 17, 81, 20), panel.Plan, LabelStyle.Plan));
        }
        parts.Add(new Control(new(271, 11, 32, 32), Text("刷新额度", "Refresh quota"),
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
        else if (panel.Rows.Length == 0)
        {
            parts.Add(new Caption(new(Inset, y + 3, Inner, 21),
                Text("正在读取 Codex 额度…", "Checking Codex quota…"), LabelStyle.Note));
            y += 40;
        }
        foreach (var row in panel.Rows)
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

        if (sessions != null) y = SessionRows(parts, y, sessions, update?.HandingOff != true);
        parts.Add(new Rule(new(Inset, y, Inner, 1)));
        parts.Add(new Caption(new(Inset, y + 13, 180, 18), panel.Sync, LabelStyle.Note));
        parts.Add(new Caption(new(212, y + 13, 80, 18), "Codex", LabelStyle.Note, true));
        parts.Add(new Control(new(302, y + 6, 34, 30), Text("退出星汐", "Quit StellaTide"), Command.Quit, "power",
            Enabled: update?.HandingOff != true));
        return new(y + 43, parts);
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
        y += 37;
        foreach (var row in page.Rows)
        {
            parts.Add(new SessionDot(new(Inset + 1, y + 6, 8, 8), row.Status));
            parts.Add(new Caption(new(36, y, 298, 19), row.Details.Title, LabelStyle.Session));
            parts.Add(new Caption(new(36, y + 19, 298, 18), $"{row.Details.Source} · {row.Details.Status}", LabelStyle.Note));
            y += 43;
        }
        return y + 3;
    }

    private static PanelLayout Settings(List<Part> parts, QuotaPanel panel, Reading reading, string? executable, bool manual,
        UpdateState update, bool checkOnLaunch, MacActivityState activity)
    {
        int y = 50;
        foreach (var mode in panel.Options)
        {
            var (title, command) = mode switch
            {
                MenuMode.FiveHours => (Text("5 小时剩余", "5-hour remaining"), Command.FiveHours),
                MenuMode.Weekly => (Text("每周剩余", "Weekly remaining"), Command.Weekly),
                MenuMode.Icon => (Text("仅图标", "Icon only"), Command.Icon),
                _ => (panel.Rows.Length < 2 ? Text("剩余百分比", "Remaining percentage")
                    : Text("剩余较少的额度", "Lowest remaining quota"), Command.Lowest)
            };
            parts.Add(new Control(new(Inset, y, Inner, 26), title, command, Enabled: !update.HandingOff,
                Checked: mode == panel.Selected));
            y += 27;
        }
        y += 6;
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
        parts.Add(new Caption(new(Inset, y + 158, 170, 19), Text("会话监测", "Session activity"), LabelStyle.Limit));
        var manage = !activity.Enabled ? Text("设置…", "Set up…")
            : activity.Titles != null ? Text("已开启 · 管理", "On · Manage") : Text("查看状态", "View status");
        parts.Add(new Control(new(190, y + 152, 148, 30), manage, Command.ActivitySettings, Enabled: !update.HandingOff));
        return SoftwareUpdate(parts, y + 192, update, checkOnLaunch);
    }

    private static PanelLayout SoftwareUpdate(List<Part> parts, int y, UpdateState update, bool checkOnLaunch)
    {
        parts.Add(new Rule(new(Inset, y, Inner, 1)));
        parts.Add(new Caption(new(Inset, y + 13, 170, 21),
            Text("软件更新", "Software update") + $" · {Program.VersionNumber}", LabelStyle.Limit));
        var action = new Rect(190, y + 7, 148, 30);
        parts.Add(update.Stage switch
        {
            UpdateStage.Downloaded => new Control(action, Text("重启并更新", "Restart & Update"), Command.RestartUpdate),
            UpdateStage.Installing or UpdateStage.Installed =>
                new Control(action, Text("正在更新…", "Updating…"), Command.RestartUpdate, Enabled: false),
            UpdateStage.ManualInstall or UpdateStage.RecoveryRequired =>
                new Control(action, Text("在访达中显示", "Show in Finder"), Command.ShowInFinder),
            _ => new Control(action,
                update.Stage == UpdateStage.Checking ? Text("正在检查…", "Checking…") : Text("检查更新", "Check now"),
                Command.CheckUpdates, Enabled: update.Stage is not (UpdateStage.Checking or UpdateStage.Downloading))
        });
        parts.Add(new Control(new(Inset, y + 40, Inner, 24),
            Text("启动时自动检查更新", "Check for updates at launch"), Command.CheckOnLaunch,
            Enabled: !update.HandingOff, Checked: checkOnLaunch));
        y += 72;

        string status = update.Stage switch
        {
            UpdateStage.Current => Text("暂无更新的 Mac 试用版。", "No newer Mac preview available."),
            UpdateStage.NetworkError when update.Release is { } failed =>
                Text($"{failed.Version} 版 ZIP 下载失败。请重试或用浏览器从 GitHub 下载后手动安装。",
                    $"Could not download {failed.Version}. Retry or use your browser to install manually."),
            UpdateStage.NetworkError => Text("连接 GitHub 失败，请检查网络后重试。", "Cannot reach GitHub. Check your connection and retry."),
            UpdateStage.RateLimited => Text("GitHub 暂时限制了访问，请稍后重试。", "GitHub limited access. Try again later."),
            UpdateStage.InvalidRelease => Text("无法核实 Mac 试用版信息，请稍后重试。", "Could not verify the Mac preview. Try again later."),
            UpdateStage.VerificationFailed => Text("更新包校验失败。请重新下载或检查更新。", "Verification failed. Retry the download or check for updates."),
            UpdateStage.SaveFailed => Text("无法安全保存 ZIP。请检查下载文件夹权限和可用空间。", "Could not save the ZIP safely. Check Downloads access and free space."),
            UpdateStage.Downloaded => Text($"已校验 {update.Release?.Version} 版 ZIP。准备好后再重启星汐。",
                $"ZIP verified. Restart StellaTide when ready to install {update.Release?.Version}."),
            UpdateStage.Installing => Text("正在启动新版，请留意 macOS 的确认提示。", "Starting the new version. Watch for a macOS prompt."),
            UpdateStage.ManualInstall when update.Issue == InstallIssue.Launch =>
                Text("新版未能启动，已恢复原版。可在访达中手动更新。", "The new app did not start. The previous version is back. Update in Finder."),
            UpdateStage.ManualInstall when update.Issue == InstallIssue.Location =>
                Text("当前安装位置无法直接更新。请在访达中解压 ZIP 并手动替换。", "Cannot update in this location. Unzip and replace the app in Finder."),
            UpdateStage.ManualInstall => Text("无法直接更新。请在访达中解压 ZIP 并手动替换。", "Automatic replacement failed. Unzip and replace the app in Finder."),
            UpdateStage.RecoveryRequired => Text("无法确认原版是否已恢复。请保留并检查访达中的备份目录。", "Could not confirm recovery. Keep and inspect the backup folder in Finder."),
            _ => string.Empty
        };
        if (status.Length != 0)
        {
            bool error = update.Stage is not (UpdateStage.Current or UpdateStage.Downloaded or UpdateStage.Installing);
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
            parts.Add(new ScrollText(new(Inset, y + 3, Inner, 78), notes));
            y += 81;
        }
        return new(y + 12, parts);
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
