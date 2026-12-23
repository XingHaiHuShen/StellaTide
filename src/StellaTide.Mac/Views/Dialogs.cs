using StellaTide.MacCheck;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal static class Dialogs
{
    internal static int Alert(string title, string message, params string[] choices)
    {
        nint alert = Get(New("NSAlert"), "autorelease");
        Send(alert, "setMessageText:", Str(title));
        Send(alert, "setInformativeText:", Str(message));
        foreach (var choice in choices) Get(alert, "addButtonWithTitle:", Str(choice));
        return (int)Get(alert, "runModal") - 1000;
    }

    private static string? Select(bool directory)
    {
        var dialog = Get(Class("NSOpenPanel"), "openPanel");
        Set(dialog, "setAllowsMultipleSelection:", false);
        Set(dialog, "setCanChooseFiles:", !directory);
        Set(dialog, "setCanChooseDirectories:", directory);
        Set(dialog, "setCanCreateDirectories:", directory);
        Set(dialog, "setShowsHiddenFiles:", !directory);
        Send(dialog, "setPrompt:", Str(directory ? Text("存到这里", "Save here") : Text("选择", "Choose")));
        Send(dialog, "setMessage:", Str(directory
            ? Text("选择存放诊断报告的文件夹。", "Choose a folder for the diagnostic report.")
            : Text("选择你信任的 Codex 可执行文件。只在本次运行中使用。", "Choose a trusted Codex executable for this run.")));
        if (Get(dialog, "runModal") != 1) return null;
        return Managed(Get(Get(dialog, "URL"), "path"));
    }

    internal static string? ChooseCli()
    {
        string? path = Select(directory: false);
        if (string.IsNullOrEmpty(path)) return null;
        return Alert(Text("用这份 Codex 查询额度？", "Use this Codex to read quota?"), path,
            Text("取消", "Cancel"), Text("运行", "Run")) == 1 ? path : null;
    }

    internal static void Export(CheckReport report)
    {
        // Snapshot the report before entering the modal loop. A concurrent
        // refresh must not change the file the tester just reviewed.
        string intro = Text("仅保存下列内容，请自行决定是否分享。", "Only the following data will be saved. Sharing is optional.");
        if (Alert(Text("预览诊断报告", "Review diagnostic report"), intro + "\n\n" + report.ToJson(),
            Text("选择文件夹…", "Choose folder…"), Text("取消", "Cancel")) != 0) return;

        if (Select(directory: true) is not { } folder) return;
        try
        {
            Reveal(Path.Combine(folder, report.Save(folder)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Alert("StellaTide · SAVE_ERROR", Text("请选择可写的文件夹后重试。", "Try again in a writable folder."),
                Text("好", "OK"));
        }
    }

    internal static void DownloadInBrowser(Uri download)
    {
        var url = Get(Class("NSURL"), "URLWithString:", Str(download.AbsoluteUri));
        if (url == 0 || !Flag(Get(Class("NSWorkspace"), "sharedWorkspace"), "openURL:", url))
        {
            Alert("StellaTide", Text("无法打开浏览器。请稍后重试下载。",
                "Could not open the browser. Retry the download later."), Text("好", "OK"));
        }
    }

    internal static void Reveal(string path)
    {
        var workspace = Get(Class("NSWorkspace"), "sharedWorkspace");
        var url = Get(Class("NSURL"), "fileURLWithPath:", Str(path));
        Send(workspace, "activateFileViewerSelectingURLs:", Get(Class("NSArray"), "arrayWithObject:", url));
    }
}
