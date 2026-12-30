using StellaTide.Infrastructure.Settings;
using StellaTide.Localization;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.MacCheck;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal static class Dialogs
{
    internal static ThemePreference Theme { get; set; }

    private static nint NewAlert()
    {
        var alert = Get(New("NSAlert"), "autorelease");
        if (MacGeneralPreferences.AppearanceName(Theme) is { } name)
            Send(Get(alert, "window"), "setAppearance:", Get(Class("NSAppearance"), "appearanceNamed:", Str(name)));
        return alert;
    }

    internal static bool ConfirmReset(ResetPrompt prompt) => Get(ResetAlert(prompt), "runModal") == 1001;

    internal static bool ConfirmDisable(string title, string message) =>
        Get(Confirmation(title, message, Text("停用", "Disable")), "runModal") == 1001;

    internal static nint ResetAlert(ResetPrompt prompt) => Confirmation(prompt.Title, prompt.Explanation, prompt.Confirm);

    private static nint Confirmation(string title, string message, string action)
    {
        var alert = NewAlert();
        Send(alert, "setMessageText:", Str(title));
        Send(alert, "setInformativeText:", Str(message));
        // Return cancels. Never let Escape or a default key confirm a change.
        var cancel = Get(alert, "addButtonWithTitle:", Str(ResetPrompt.Cancel));
        var confirm = Get(alert, "addButtonWithTitle:", Str(action));
        Send(cancel, "setKeyEquivalent:", Str("\r"));
        Send(confirm, "setKeyEquivalent:", Str(""));
        return alert;
    }

    internal static int Alert(string title, string message, params string[] choices)
    {
        nint alert = NewAlert();
        Send(alert, "setMessageText:", Str(title));
        Send(alert, "setInformativeText:", Str(message));
        foreach (var choice in choices) Get(alert, "addButtonWithTitle:", Str(choice));
        return (int)Get(alert, "runModal") - 1000;
    }

    internal static string? RequestGitHubToken(bool replacing)
    {
        var (alert, menu) = GitHubTokenPrompt(replacing);
        var field = Get(alert, "accessoryView");
        var app = Get(Class("NSApplication"), "sharedApplication");
        var previousMenu = Get(Get(app, "mainMenu"), "retain");
        try
        {
            Send(app, "setMainMenu:", menu);
            if (Get(alert, "runModal") != 1000) return null;
            Send(field, "validateEditing");
            return GitHubTokenCandidate(Get(field, "stringValue"));
        }
        finally
        {
            Flag(field, "abortEditing");
            Send(field, "setStringValue:", Str(""));
            Send(app, "setMainMenu:", previousMenu);
            Send(previousMenu, "release");
        }
    }

    internal static string GitHubTokenCandidate(nint value)
    {
        // Bound the native paste before conversion. UTF8String is NUL-terminated,
        // so also reject any prefix shorter than the original UTF-16 string.
        var length = Get(value, "length");
        if (length is <= 0 or > 4096) return string.Empty;
        var token = Managed(value);
        return token != null && token.Length == length ? token : string.Empty;
    }

    internal static (nint Alert, nint Menu) GitHubTokenPrompt(bool replacing)
    {
        var alert = NewAlert();
        var name = Str(Strings.Get("Update_TokenName"));
        Send(alert, "setMessageText:", replacing ? Str(Strings.Get("Update_ReplaceTokenTitle")) : name);
        Send(alert, "setInformativeText:", Str(Text(
            "请粘贴细粒度个人访问令牌，只需公开仓库的只读权限。星汐仅用它查询本仓库的 Mac 版本，验证通过后才保存到当前用户的本机钥匙串。",
            "Paste a fine-grained token with read-only access to public repositories. " +
            "StellaTide uses it only to check this repository for Mac releases. " +
            "After verification, StellaTide saves it in your local keychain on this Mac.")));
        var field = View(Class("NSSecureTextField"), new Rect(0, 0, 300, 24));
        Send(field, "setAccessibilityLabel:", name);
        Send(alert, "setAccessoryView:", field);
        var verify = Get(alert, "addButtonWithTitle:", Str(Strings.Get("Update_VerifyToken")));
        var cancel = Get(alert, "addButtonWithTitle:", Str(Strings.Get("Common_Cancel")));
        Send(verify, "setKeyEquivalent:", Str("\r"));
        Send(cancel, "setKeyEquivalent:", Str("\u001b"));
        Send(Get(alert, "window"), "setInitialFirstResponder:", field);

        // The accessory app has no Edit menu. Route ⌘V and ⌘A to the active
        // field editor through AppKit's responder chain for this dialog only.
        var menu = Get(New("NSMenu"), "autorelease");
        var edit = Get(New("NSMenu"), "autorelease");
        var item = Get(menu, "addItemWithTitle:action:keyEquivalent:", Str(Text("编辑", "Edit")), 0, Str(""));
        Send(item, "setSubmenu:", edit);
        Get(edit, "addItemWithTitle:action:keyEquivalent:", Str(Text("粘贴", "Paste")), Sel("paste:"), Str("v"));
        Get(edit, "addItemWithTitle:action:keyEquivalent:", Str(Text("全选", "Select All")), Sel("selectAll:"), Str("a"));
        return (alert, menu);
    }

    internal static nint FilePicker(bool directory, bool agy = false)
    {
        var dialog = Get(Class("NSOpenPanel"), "openPanel");
        Set(dialog, "setAllowsMultipleSelection:", false);
        Set(dialog, "setCanChooseFiles:", !directory);
        Set(dialog, "setCanChooseDirectories:", directory);
        Set(dialog, "setCanCreateDirectories:", directory);
        Set(dialog, "setShowsHiddenFiles:", !directory);
        Set(dialog, "setTreatsFilePackagesAsDirectories:", agy);
        Send(dialog, "setPrompt:", Str(directory ? Text("存到这里", "Save here") : Text("选择", "Choose")));
        Send(dialog, "setMessage:", Str(directory
            ? Text("选择存放诊断报告的文件夹。", "Choose a folder for the diagnostic report.")
            : agy ? Text("选择官方 agy 文件。可进入 .app 包，或按 ⇧⌘G 前往所在文件夹。",
                "Choose the official agy executable. Open an .app package or use ⇧⌘G to go to its folder.")
            : Text("选择你信任的 Codex 可执行文件。只在本次运行中使用。", "Choose a trusted Codex executable for this run.")));
        return dialog;
    }

    private static string? Select(bool directory, bool agy = false)
    {
        var dialog = FilePicker(directory, agy);
        if (Get(dialog, "runModal") != 1) return null;
        return Managed(Get(Get(dialog, "URL"), "path"));
    }

    internal static string? ChooseCli()
    {
        string? path = Select(directory: false);
        if (string.IsNullOrEmpty(path)) return null;
        return Alert(Text("用这份 Codex 查询额度？", "Use this Codex to read quota?"), path,
            Localize("Common_Cancel"), Text("运行", "Run")) == 1 ? path : null;
    }

    internal static string? ChooseAgy()
    {
        if (Select(directory: false, agy: true) is not { Length: > 0 } path) return null;
        return Get(AgyPrompt(path), "runModal") == 1001 ? path : null;
    }

    internal static nint AgyPrompt(string path)
    {
        var message = Text("星汐将记住此路径，核验 Google 签名和文件版本后仅查询额度。",
            "StellaTide will save this path and verify the Google signature and file version before reading quota.");
        return Confirmation(Text("使用这份 agy？", "Use this agy executable?"), $"{message}\n\n{path}",
            Text("使用并检测", "Use and check"));
    }

    internal static void Export(CheckReport report)
    {
        // Snapshot the report before entering the modal loop. A concurrent
        // refresh must not change the file the tester just reviewed.
        string intro = Text("仅保存下列内容，请自行决定是否分享。", "Only the following data will be saved. Sharing is optional.");
        if (Alert(Text("预览诊断报告", "Review diagnostic report"), intro + "\n\n" + report.ToJson(),
            Text("选择文件夹…", "Choose folder…"), Localize("Common_Cancel")) != 0) return;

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
