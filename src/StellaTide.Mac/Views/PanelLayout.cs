using StellaTide.Mac.Infrastructure.AppKit;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal enum Command
{
    Refresh = 1, Settings, ChooseCli, Automatic, Export, Quit,
    FiveHours, Weekly, Lowest, Icon
}

internal enum LabelStyle { Heading, Plan, Limit, Value, Note, Positive, Negative, Warning, Path }

internal abstract record Part(Rect Bounds);
internal sealed record Caption(Rect Box, string Value, LabelStyle Style, bool Right = false) : Part(Box);
internal sealed record Control(Rect Box, string Name, Command Action, string? Symbol = null,
    bool Enabled = true, bool? Checked = null) : Part(Box);
internal sealed record Meter(Rect Box, QuotaRow Row) : Part(Box);
internal sealed record Rule(Rect Box) : Part(Box);
internal sealed record Logo(Rect Box) : Part(Box);

// All dimensions are points from the top left. The native renderer converts to
// AppKit coordinates once the number of available quota windows is known.
internal sealed record PanelLayout(int Height, List<Part> Parts)
{
    internal const int Width = 352;
    private const int Inset = 18;
    private const int Inner = Width - Inset * 2;

    internal static PanelLayout Build(QuotaPanel panel, Reading reading, bool settings,
        string? executable, bool manual)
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
            return Settings(parts, panel, reading, executable, manual);
        }

        if (panel.Plan.Length != 0)
        {
            parts.Add(new Caption(new(Program.Chinese ? 94 : 143, 17, 81, 20), panel.Plan, LabelStyle.Plan));
        }
        parts.Add(new Control(new(271, 11, 32, 32), Text("刷新额度", "Refresh quota"),
            Command.Refresh, "arrow.clockwise", !reading.Refreshing));
        parts.Add(new Control(new(304, 11, 32, 32), Text("设置", "Settings"), Command.Settings, "gearshape"));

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

        parts.Add(new Rule(new(Inset, y, Inner, 1)));
        parts.Add(new Caption(new(Inset, y + 13, 180, 18), panel.Sync, LabelStyle.Note));
        parts.Add(new Caption(new(212, y + 13, 80, 18), "Codex", LabelStyle.Note, true));
        parts.Add(new Control(new(302, y + 6, 34, 30), Text("退出星汐", "Quit StellaTide"), Command.Quit, "power"));
        return new(y + 43, parts);
    }

    private static PanelLayout Settings(List<Part> parts, QuotaPanel panel, Reading reading, string? executable, bool manual)
    {
        int y = 54;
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
            parts.Add(new Control(new(Inset, y, Inner, 26), title, command, Checked: mode == panel.Selected));
            y += 29;
        }
        y += 9;
        parts.Add(new Rule(new(Inset, y, Inner, 1)));
        parts.Add(new Caption(new(Inset, y + 13, Inner, 21),
            ("Codex CLI " + reading.Report?.CliVersion).TrimEnd(), LabelStyle.Limit));
        parts.Add(new Caption(new(Inset, y + 39, Inner, 19), executable ??
            (reading.Refreshing ? Text("正在查找…", "Locating…") : Text("未找到可执行文件", "Executable not found")),
            LabelStyle.Path));
        parts.Add(new Control(new(14, y + 64, 162, 30), Text("选择 Codex…", "Choose Codex…"), Command.ChooseCli,
            Enabled: !reading.Refreshing));
        parts.Add(new Control(new(176, y + 64, 162, 30), Text("恢复自动查找", "Use automatic path"), Command.Automatic,
            Enabled: manual && !reading.Refreshing));
        parts.Add(new Rule(new(Inset, y + 106, Inner, 1)));
        var status = reading.Refreshing ? panel.Sync :
            reading.Report is { } report ? $"{report.Stage}.{report.Result}" :
            reading.Error is { } error ? $"Request.{error}" : panel.Sync;
        parts.Add(new Caption(new(Inset, y + 123, 170, 18), status, LabelStyle.Note));
        parts.Add(new Control(new(190, y + 117, 148, 30), Text("导出诊断…", "Export report…"), Command.Export,
            Enabled: reading.Report != null && !reading.Refreshing));
        return new(y + 160, parts);
    }
}
