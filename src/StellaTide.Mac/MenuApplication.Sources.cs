using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Domain;
using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Views;
using StellaTide.Views.ViewModels;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac;

internal sealed partial class MenuApplication
{
    private SourcePreferences _sources = SourcePreferences.NewInstall;
    private SourcePreferences _draft = SourcePreferences.NewInstall;
    private QuotaSource _viewing;
    private TokenChart? _antigravityChart;
    private UsageAnalysisRange _antigravityRange;
    private bool? _geminiExpanded;
    private bool? _thirdPartyExpanded;
    private bool _iconOnly;
    private bool _invalidSettings;
    private Page _sourcesBackPage = Page.Home;
    private Page _generalBackPage = Page.Settings;
    private Page _pluginsBackPage = Page.Settings;
    private Command? _sourceDialog;
    private Task _stoppingCodex = Task.CompletedTask;

    private static MacPanelPlugins CreatePlugins(long disabledMask, MacActivityController? activity) =>
        new(disabledMask, selection => SavePreference(DisabledPluginsKey, selection.DisabledMask),
            _ => Console.Error.WriteLine("StellaTide · MAC_PLUGIN_FAILED"), activity);

    private SourcePanelState SourceState() => new(
        _sources.SetupComplete ? _sources : _draft, _antigravity.Current, _viewing,
        _geminiExpanded, _thirdPartyExpanded, _plugins.Catalog.Selection.IsEnabled(PluginOption.Overview.Id),
        _iconOnly, !_stoppingCodex.IsCompleted, _invalidSettings, _general.Mode);

    private void LoadSources(bool upgraded)
    {
        (_sources, _invalidSettings) = MacSourceStore.Load(upgraded);
        var iconKey = Str(MacSourceStore.IconOnly);
        bool? saved = Get(Defaults, "objectForKey:", iconKey) == 0 ? null : Get(Defaults, "integerForKey:", iconKey) == 1;
        (_general, _iconOnly) = _general.MigrateIcon(saved, () => SavePreference(MacSourceStore.IconOnly, 1));

        ResetTemporaryView();
        ApplySources();
        Render();
        if (!_sources.SetupComplete) OnMainThread(_target, "chooseSources:");
    }

    private void SetIconOnly(bool enabled)
    {
        _iconOnly = enabled;
        SavePreference(MacSourceStore.IconOnly, enabled ? 1 : 0);
        Render();
    }

    private void ResetTemporaryView()
    {
        _viewing = _sources.Pinned;
        ResetGroups();
    }

    private void ResetGroups()
    {
        _geminiExpanded = null;
        _thirdPartyExpanded = null;
    }

    private bool SaveSources(SourcePreferences next)
    {
        if (next == _sources) return true;
        if (!_stoppingCodex.IsCompleted || _updates.State.HandingOff || _relaunch != null) return false;
        // A fresh opt-in must not inherit orphaned grants, even if the
        // application was restored without its previous revocation marker.
        bool Save() => MacSourceStore.Save(next, _invalidSettings || _sources.CodexEnabled != next.CodexEnabled);
        var saved = !next.CodexEnabled && _codex?.Resets.Current is { } controller
            ? controller.TryDisableSource(Save) : Save();
        if (!saved)
        {
            Dialogs.Alert(SourceSettingsPanel.Title,
                Text("无法保存来源设置，请重试。", "Could not save source settings. Please try again."), Text("好", "OK"));
            return false;
        }
        var previous = _sources;
        _sources = next;
        _invalidSettings = false;
        if (!previous.SetupComplete || !next.IsEnabled(_viewing)) ResetTemporaryView();
        else if (previous.AgyPath != next.AgyPath || previous.AntigravityEnabled != next.AntigravityEnabled)
            ResetGroups();
        ApplySources();
        return true;
    }

    private void ApplySources()
    {
        _general = _general.WithPin(_sources);
        ApplyTokenModules();
        _antigravity.Configure(_sources);
        if (_sources.CodexEnabled == (_codex != null)) return;
        var previous = _codex;
        var oldPlugins = _plugins;
        _codex = _sources.CodexEnabled ? new(QueueRender, SaveActivityPreference) : null;
        _plugins = CreatePlugins(oldPlugins.Catalog.Selection.DisabledMask, _codex?.Activity);
        if (previous != null)
        {
            _sessions.Hide();
            _creditPages = null;
            _stoppingCodex = StopCodexAsync(previous, oldPlugins);
            // Re-enable controls only after the task reports completion.
            _ = _stoppingCodex.ContinueWith(_ => QueueRender(), TaskScheduler.Default);
        }
        else
        {
            // The inactive catalog has no worker or listener.
            oldPlugins.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _codex!.Start(_plugins, MacSourceStore.MonitorSessions(), _codexPath);
        }
    }

    private bool AnalysisEnabled => _plugins.Catalog.Selection.IsEnabled(PluginOption.UsageAnalysis.Id);

    private void ApplyTokenModules()
    {
        var modules = TokenModules.From(_plugins.Catalog.Selection);
        _antigravity.SetTokenModules(modules);
        bool enabled = _sources.SetupComplete && _sources.AntigravityEnabled;
        if (enabled && modules.Activity) _antigravityChart ??= new(QuotaSource.Antigravity);
        else _antigravityChart = null;
        if (!enabled || !modules.Analysis) _antigravityRange = UsageAnalysisRange.Today;
    }

    private ((TokenHistory History, TokenSelection Selection)? Chart, UsageAnalysisPresentation? Analysis)
        HomeTokens(DateTimeOffset now)
    {
        if (_page != Page.Home || !_sources.SetupComplete || !_sources.IsEnabled(_viewing)) return default;
        if (_viewing == QuotaSource.Codex) return (_plugins.Tokens(now), _plugins.Analysis(now));
        var tokens = _antigravity.Tokens.For(QuotaSource.Antigravity);
        var today = DateOnly.FromDateTime(now.DateTime);
        return (_antigravityChart?.Show(tokens.Activity, today), AnalysisEnabled
            ? UsageAnalysisPresentation.From(tokens.Analysis, _antigravityRange, today, QuotaSource.Antigravity)
            : null);
    }

    private static async Task StopCodexAsync(MacCodexRun previous, MacPanelPlugins plugins)
    {
        try { await previous.StopAsync(plugins, clean: false, revoke: true).ConfigureAwait(false); }
        catch (Exception) { Console.Error.WriteLine("StellaTide · MAC_SOURCE_STOP"); }
    }

    private void ToggleSourceOption(nint sender, Command command)
    {
        if (_panel?.CurrentPart(sender) is not Control { Enabled: true, Checked: { } current } control ||
            control.Action != command) return;
        // Undo NSButton's optimistic toggle until confirmation and persistence succeed.
        Send(sender, "setState:", current ? 1 : 0);
        if (_relaunch != null || _updates.State.HandingOff || _sourceDialog != null) return;
        if (command == Command.ToggleIconOnly)
        {
            if (_page == Page.General) SetIconOnly(!current);
            return;
        }
        if (_page != Page.Sources || !_stoppingCodex.IsCompleted) return;
        var source = command == Command.ToggleCodex ? QuotaSource.Codex : QuotaSource.Antigravity;
        if (!_sources.SetupComplete)
            _draft = _draft.Enable(source, !current) with { SetupComplete = false };
        else if (current)
        {
            OpenSourceDialog(command);
            return;
        }
        else SaveSources(_sources.Enable(source, true));
        Render(focus: command);
    }

    private void OpenSourceDialog(Command command)
    {
        _sourceDialog = command;
        if (_panel?.IsVisible == true) _panel.Close();
        else OnMainThread(_target, "sourceDialog:");
    }

    private void ShowSourceDialog()
    {
        if (_sourceDialog is not { } command) return;
        try
        {
            if (_relaunch != null || _updates.State.HandingOff || !_stoppingCodex.IsCompleted) return;
            Send(_application, "activate");
            if (command == Command.ChooseAgy)
            {
                if (Dialogs.ChooseAgy() is { } path && !_stopping && _sources.AntigravityEnabled)
                {
                    if (_sources.AgyPath == path) _antigravity.Refresh();
                    else SaveSources(_sources with { AgyPath = path });
                }
            }
            else
            {
                bool codex = command == Command.ToggleCodex;
                var source = codex ? QuotaSource.Codex : QuotaSource.Antigravity;
                var next = _sources.Enable(source, false);
                var selection = (SourceState() with { Preferences = next }).Selection;
                var message = !next.HasAny
                    ? Text("将停止所有监测，保留星汐入口、设置和更新。", "All monitoring will stop. Settings and updates stay available.")
                    : _sources.Pinned == source
                        ? Text($"常显额度将切换到 {selection}。", $"The menu bar will switch to {selection}.")
                        : Text($"常显额度仍为 {selection}。", $"The menu bar will keep showing {selection}.");
                if (codex) message += Text("\n将撤销所有 Codex 账号的自动用卡授权。已发请求记录和未读提醒会保留。",
                    "\nAutomatic reset permission will be revoked for every Codex account. Pending requests and unread reminders will be kept.");
                if (Dialogs.ConfirmDisable(Text($"停用 {source}？", $"Disable {source}?"), message) && !_stopping)
                    SaveSources(next);
            }
        }
        finally { _sourceDialog = null; }
        if (!_stopping && _panel?.IsVisible == false && Get(_button, "window") != 0)
        {
            _page = Page.Sources;
            Toggle();
        }
    }

    private bool PerformSourceCommand(Command command)
    {
        switch (command)
        {
            case Command.Sources:
                if (_page is not (Page.Home or Page.Settings or Page.Plugins or Page.General)) return true;
                _sourcesBackPage = _page;
                _page = Page.Sources;
                if (_sources.AntigravityEnabled) _antigravity.Refresh(force: false);
                break;
            case Command.SkipSources:
            case Command.FinishSources:
                if (_page != Page.Sources || !_stoppingCodex.IsCompleted) return true;
                if (!_sources.SetupComplete)
                {
                    var chosen = command == Command.SkipSources ? SourcePreferences.NewInstall : _draft;
                    if (!SaveSources(chosen with { SetupComplete = true })) return true;
                }
                _page = _sourcesBackPage;
                break;
            case Command.ChooseAgy:
            case Command.AutomaticAgy:
            case Command.RetryAgy:
                if (_page != Page.Sources || !_sources.AntigravityEnabled || _sourceDialog != null) return true;
                if (command == Command.ChooseAgy)
                {
                    OpenSourceDialog(command);
                    return true;
                }
                if (command == Command.AutomaticAgy) SaveSources(_sources with { AgyPath = null });
                else _antigravity.Refresh();
                break;
            case Command.ViewCodex:
            case Command.ViewAntigravity:
                if (_page != Page.Home || !_sources.BothEnabled) return true;
                var target = command == Command.ViewCodex ? QuotaSource.Codex : QuotaSource.Antigravity;
                _viewing = target;
                if (target == QuotaSource.Antigravity) _antigravity.Refresh(force: false);
                break;
            case Command.ToggleGemini:
                if (_page != Page.Home || _viewing != QuotaSource.Antigravity) return true;
                _geminiExpanded = !SourceState().ShowGemini;
                Render(focus: command);
                return true;
            case Command.ToggleThirdParty:
                if (_page != Page.Home || _viewing != QuotaSource.Antigravity) return true;
                _thirdPartyExpanded = !SourceState().ShowThirdParty;
                Render(focus: command);
                return true;
            case Command.PinCodexFiveHour:
            case Command.PinCodexWeekly:
                if (_page != Page.Home || _viewing != QuotaSource.Codex || _codex == null) return true;
                SaveSources(_sources.PinCodex(command == Command.PinCodexWeekly
                    ? DisplayedLimitPreference.Weekly : DisplayedLimitPreference.FiveHour));
                break;
            case Command.PinGeminiFiveHour:
            case Command.PinGeminiWeekly:
            case Command.PinThirdPartyFiveHour:
            case Command.PinThirdPartyWeekly:
                if (_page != Page.Home || _viewing != QuotaSource.Antigravity || !_sources.AntigravityEnabled) return true;
                var group = command is Command.PinGeminiFiveHour or Command.PinGeminiWeekly
                    ? AntigravityGroup.Gemini : AntigravityGroup.ThirdParty;
                var window = command is Command.PinGeminiWeekly or Command.PinThirdPartyWeekly
                    ? DisplayedLimitPreference.Weekly : DisplayedLimitPreference.FiveHour;
                SaveSources(_sources.Pin(group, window));
                break;
            case Command.Sessions:
                if (_page != Page.Home || _codex == null) return true;
                _page = Page.Sessions;
                break;
            case Command.SessionsBack:
                _sessions.Hide();
                _page = Page.Home;
                break;
            default:
                return false;
        }
        Render();
        return true;
    }
}
