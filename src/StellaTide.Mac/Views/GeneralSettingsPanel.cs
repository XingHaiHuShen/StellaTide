using StellaTide.Application;
using StellaTide.Infrastructure.Settings;
using StellaTide.Mac.Infrastructure.AppKit;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal readonly record struct GeneralChoice(int Value, string Title);

internal sealed record GeneralPicker(Rect Box, GeneralOption Option, string Label, int Selected,
    GeneralChoice[] Choices, bool Enabled) : Part(Box)
{
    internal bool Allows(long value) => Enabled && Choices.Any(choice => choice.Value == value);
}

internal static class GeneralSettingsPanel
{
    internal static string ModeTitle(MenuMode mode, bool multiple) => mode switch
    {
        MenuMode.FiveHours => Text("5 小时剩余", "5-hour remaining"),
        MenuMode.Weekly => Text("每周剩余", "Weekly remaining"),
        MenuMode.Icon => Text("仅图标", "Icon only"),
        _ => multiple ? Text("剩余较少的额度", "Lowest remaining quota") : Text("剩余百分比", "Remaining percentage")
    };

    internal static PanelLayout Build(QuotaPanel quota, MacGeneralPreferences preferences, MacLoginState login,
        bool handingOff, bool settingsUnavailable = false)
    {
        var parts = new List<Part>
        {
            new Logo(new(18, 14, 26, 26)),
            new Caption(new(52, 16, 202, 23), Localize("Settings_TabGeneral"), LabelStyle.Heading),
            new Control(new(261, 12, 76, 30), Text("返回", "Back"), Command.Settings, Enabled: !handingOff),
            new Rule(new(18, 53, 316, 1))
        };
        int y = 62;
        void Picker(GeneralOption option, string label, int selected, params GeneralChoice[] choices)
        {
            parts.Add(new Caption(new(18, y + 6, 106, 20), label, LabelStyle.Limit));
            parts.Add(new GeneralPicker(new(128, y, 210, 30), option, label, selected, choices, !handingOff));
            y += 38;
        }

        var system = Localize("Settings_FollowSystem");
        Picker(GeneralOption.Quota, Localize("Settings_DisplayedLimit_Title"), (int)quota.Selected,
            quota.Options.Select(mode => new GeneralChoice((int)mode, ModeTitle(mode, quota.Options.Length > 2))).ToArray());
        Picker(GeneralOption.Theme, Localize("Settings_Theme_Title"), (int)preferences.Theme,
            new((int)ThemePreference.System, system),
            new((int)ThemePreference.Light, Localize("Settings_Theme_Light")),
            new((int)ThemePreference.Dark, Localize("Settings_Theme_Dark")));
        Picker(GeneralOption.Language, Localize("Settings_Language_Title"), (int)preferences.Language,
            new((int)LanguagePreference.System, system),
            new((int)LanguagePreference.SimplifiedChinese, Localize("Settings_Language_Chinese")),
            new((int)LanguagePreference.English, Localize("Settings_Language_English")));
        Picker(GeneralOption.Time, Localize("Settings_TimeFormat_Title"), (int)preferences.TimeFormat,
            new((int)TimeFormatPreference.Automatic, system),
            new((int)TimeFormatPreference.TwentyFourHour, Localize("Settings_TimeFormat_TwentyFourHour")),
            new((int)TimeFormatPreference.TwelveHour, Localize("Settings_TimeFormat_TwelveHour")));

        parts.Add(new Rule(new(18, y + 1, 316, 1)));
        bool pending = login.Status == MacLoginStatus.RequiresApproval;
        if (pending)
        {
            parts.Add(new Caption(new(18, y + 15, 174, 20), Text("登录启动待批准", "Approval required"), LabelStyle.Limit));
            parts.Add(new Control(new(196, y + 9, 142, 30), Text("取消申请", "Cancel request"),
                Command.DisableLogin, Enabled: !handingOff));
        }
        else
        {
            bool enabled = login.Status == MacLoginStatus.Enabled;
            parts.Add(new Control(new(18, y + 10, 316, 26), Text("登录时打开星汐", "Open StellaTide at login"),
                enabled ? Command.DisableLogin : Command.EnableLogin,
                Enabled: !handingOff && (login.CanEnable || login.CanDisable), Checked: enabled));
        }
        y += 44;
        var hint = LoginHint(login, settingsUnavailable);
        if (hint.Length > 0)
        {
            parts.Add(new Caption(new(18, y, 316, 52), hint, LabelStyle.Warning));
            y += 54;
        }
        parts.Add(new Control(new(14, y, 324, 30), Text("在系统设置中查看登录项…", "Open Login Items in System Settings…"),
            Command.LoginSettings, Enabled: !handingOff));
        return new(y + 43, parts);
    }

    private static string LoginHint(MacLoginState login, bool settingsUnavailable)
    {
        if (settingsUnavailable) return Text("请手动打开「系统设置 → 通用 → 登录项与扩展」。",
            "Open System Settings → General → Login Items & Extensions.");
        if (login.Issue == MacLoginIssue.ChangeFailed) return Text("未能更改登录项，请检查系统设置后重试。",
            "Couldn’t change the login item. Check System Settings and try again.");
        if (login.Issue is MacLoginIssue.Translocated or MacLoginIssue.Location)
            return Text("请用访达将星汐放入「应用程序」，从那里重新打开后再设置登录启动。",
                "Move StellaTide to Applications in Finder, then reopen it there to set up launch at login.");
        return login.Status switch
        {
            MacLoginStatus.RequiresApproval => Text("请在系统设置中允许星汐登录时打开。也可以取消申请。",
                "Allow StellaTide to open at login in System Settings, or cancel the request."),
            MacLoginStatus.NotFound => Text("系统找不到登录项。请确认应用位置后重新开启。",
                "Login item not found. Check the app location, then enable it again."),
            MacLoginStatus.Unavailable => Text("无法读取登录项状态，请在系统设置中核实。",
                "Login item status unavailable. Check System Settings."),
            _ => ""
        };
    }

    internal static nint CreatePicker(GeneralPicker picker, nint target)
    {
        var button = PopUpButton(picker.Bounds);
        Send(button, "setTag:", (nint)picker.Option);
        foreach (var choice in picker.Choices)
        {
            Send(button, "addItemWithTitle:", Str(choice.Title));
            Send(Get(button, "lastItem"), "setTag:", choice.Value);
        }
        Flag(button, "selectItemWithTag:", picker.Selected);
        Send(button, "setAccessibilityLabel:", Str(picker.Label));
        Send(button, "setTarget:", target);
        Send(button, "setAction:", Sel("selectGeneral:"));
        Set(button, "setEnabled:", picker.Enabled);
        return button;
    }
}
