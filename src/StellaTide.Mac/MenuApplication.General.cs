using System.Globalization;
using StellaTide.Infrastructure.Settings;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Mac.Views;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac;

internal sealed partial class MenuApplication
{
    private readonly MacLoginItem _loginItem = new();
    private readonly CultureInfo _systemRegion = CultureInfo.CurrentCulture;
    private readonly CultureInfo _systemLanguage = CultureInfo.CurrentUICulture;
    private MacGeneralPreferences _general;
    private MacLoginState _login;
    private bool _loginSettingsFailed;
    private bool _observingAppearance;

    private void SelectGeneral(nint sender)
    {
        if (_relaunch != null || _page != Page.General || _updates.State.HandingOff ||
            _panel?.CurrentPart(sender) is not GeneralPicker { Enabled: true } picker) return;
        var selected = Get(sender, "selectedItem");
        if (selected == 0) return;
        var value = Get(selected, "tag");
        if (!picker.Allows(value)) return;
        ChangeGeneral(picker.Option, (int)value);
    }

    private void ChangeGeneral(GeneralOption option, int value)
    {
        var next = _general.With(option, value);
        if (next == _general) return;
        _general = next;
        SavePreference(MacGeneralPreferences.Key(option), value);
        if (option == GeneralOption.Language) ApplyLanguage();
        if (option == GeneralOption.Theme) ApplyAppearance();
        Render();
    }

    private void RefreshLoginStatus()
    {
        _loginSettingsFailed = false;
        _login = _loginItem.Read();
        Render();
    }

    private void ChangeLogin(nint sender)
    {
        if (_relaunch != null || _page != Page.General || _updates.State.HandingOff ||
            _panel?.CurrentPart(sender) is not Control { Enabled: true, Action: Command.EnableLogin or Command.DisableLogin } control)
            return;
        // NSButton flips before delivering the action. On a second failure
        // the layout may compare equal, so undo that optimistic flip first.
        if (control.Checked is { } previous) Send(sender, "setState:", previous ? 1 : 0);
        _loginSettingsFailed = false;
        _login = _loginItem.SetEnabled(control.Action == Command.EnableLogin);
        Render();
    }

    private void ApplyLanguage()
    {
        // Use the app's supported system localization, independently of
        // regional clock settings and of any previous in-app language choice.
        var bundle = Get(Class("NSBundle"), "mainBundle");
        var language = Managed(Get(Get(bundle, "preferredLocalizations"), "firstObject"));
        var locale = Get(Class("NSLocale"), "currentLocale");
        var clock = Managed(Get(Class("NSDateFormatter"), "dateFormatFromTemplate:options:locale:", Str("jmm"), 0, locale));
        var region = MacLocalization.RegionalClock(_systemRegion, Managed(Get(locale, "localeIdentifier")), clock);
        MacLocalization.Apply(MacLocalization.DisplayCulture(_general.Language, language, _systemLanguage), region);
    }

    private void ApplyAppearance()
    {
        var name = MacGeneralPreferences.AppearanceName(_general.Theme);
        var appearance = name == null ? 0 : Get(Class("NSAppearance"), "appearanceNamed:", Str(name));
        _panel?.SetAppearance(appearance);
        Dialogs.Theme = _general.Theme;
    }
}
