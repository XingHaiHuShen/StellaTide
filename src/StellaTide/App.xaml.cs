using System.Windows;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Application.Updates;
using StellaTide.Domain;
using StellaTide.Infrastructure;
using StellaTide.Infrastructure.Antigravity;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Codex.Hooks;
using StellaTide.Infrastructure.Logging;
using StellaTide.Infrastructure.Preview;
using StellaTide.Infrastructure.Settings;
using StellaTide.Infrastructure.Updates;
using StellaTide.Infrastructure.Windows;
using StellaTide.Localization;
using StellaTide.Views;
using StellaTide.Views.Controls;

namespace StellaTide;

public partial class App : System.Windows.Application, IDisposable
{
    private const string SingleInstanceMutexName = @"Local\StellaTide.SingleInstance";
    private readonly MainWindowCloseState _closeState = new();
    private SingleInstanceGuard? _singleInstanceGuard;
    private FileLogger? _logger;
    private GlobalExceptionHandler? _exceptionHandler;
    private AppThemeController? _themeController;
    private TrayIconService? _trayIcon;
    private WindowsSources? _sources;
    private WindowsModuleSelection? _sections;
    private SystemClockMonitor? _clockMonitor;
    private GitHubUpdateSource? _updateSource;
    private UpdateService? _updates;
    private readonly AppLanguageController? _languageController;
    private bool _disposed;

    public App() { }

    public App(AppLanguageController languageController)
    {
        ArgumentNullException.ThrowIfNull(languageController);
        _languageController = languageController;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceGuard = SingleInstanceGuard.TryAcquire(SingleInstanceMutexName);
        if (_singleInstanceGuard is null)
        {
            Shutdown();
            return;
        }

        _logger = new FileLogger(AppPaths.LogDirectory);
        _exceptionHandler = new GlobalExceptionHandler(this, _logger);

        try
        {
            var usagePreviewEnabled = Program.IsUsagePreview(e.Args);
            if (usagePreviewEnabled) _logger.Info("Usage preview mode is active.");
            var sourceStore = new SourcePreferenceStore();
            using var updateStarted = WindowsUpdateInstaller.TakeStartupSignal();
            var initial = usagePreviewEnabled ? (SourcePreferences.Legacy, false)
                : sourceStore.LoadForStartup(updateStarted != null, AppPaths.LegacyDataDirectory);
            _sections = new WindowsModuleSelection(new DetailedViewSectionsStore());
            var timeFormat = new WindowsTimeFormat(new TimeFormatPreferenceStore());
            var language = _languageController ?? new AppLanguageController(new LanguagePreferenceStore());
            _updateSource = new GitHubUpdateSource();
            _updates = new UpdateService(_updateSource, new WindowsUpdateInstaller(),
                typeof(App).Assembly.GetName().Version!,
                usagePreviewEnabled ? null : new PersonalUpdateChannel(_updateSource, new UpdateTokenStore()));

            void Post(Action action)
            {
                if (!Dispatcher.HasShutdownStarted)
                {
                    Dispatcher.BeginInvoke(action);
                }
            }

            void ReportError(Exception error) =>
                _logger.LogError($"Widget data or presentation error ({error.GetType().Name}).");

            WindowsCodexRun CreateCodex()
            {
                var appServerSession = new CodexAppServerSession();
                var codexUsageProvider = new CodexUsageProvider(appServerSession);
                IUsageProvider usageProvider = codexUsageProvider;
                IRateLimitResetConsumer resetConsumer =
                    new CodexRateLimitResetConsumer(
                        appServerSession,
                        new RateLimitResetAttemptStore());
#if DEBUG || USAGE_PREVIEW
                if (usagePreviewEnabled)
                {
                    var previewProvider = new PreviewUsageProvider(codexUsageProvider);
                    usageProvider = previewProvider;
                    resetConsumer = previewProvider;
                }
#endif
                var usageMonitor = new UsageMonitor(usageProvider);
                usageMonitor.DiagnosticMessage += (_, message) => _logger.Info(message);
                var resetUseCase = new RateLimitResetUseCase(resetConsumer, usageMonitor);
                var automatic = new AutoResetService(usageMonitor, resetUseCase,
                    usagePreviewEnabled ? null : new AutoResetPreferenceStore());
                var usage = new UsagePresenter(
                    usageMonitor, new DisplayedLimitPreferenceStore(), timeFormat, Post, ReportError);

                var modules = default(TokenModules);
                LocalTokenUsageSource? local = null;
                IDataSource<TokenReadings> CreateTokenSource()
                {
                    local ??= new LocalTokenUsageSource(CodexHomeDirectory.Resolve(),
                        cachePath: System.IO.Path.Combine(AppPaths.LocalDataDirectory, "token-activity.cache"));
                    var monitor = new TokenActivityMonitor(QuotaSource.Codex, modules,
                        static () => new CodexAccountTokenSource(new CodexAppServerSession()), local.ReadUsage,
                        usage: usageMonitor);
                    monitor.DiagnosticMessage += (_, message) => _logger.Info(message);
                    return monitor;
                }

                var tokens = usagePreviewEnabled
                    ? new DataFeed<TokenReadings>(default, ReportError)
                    : new DataFeed<TokenReadings>(CreateTokenSource, Post, ReportError);

                WindowsSessionActivityPlugin.Runtime CreateSessionActivity()
                {
                    if (usagePreviewEnabled)
                    {
                        var preview = new PreviewSessionActivity();
                        return new(new CodexActivityMonitor(preview), preview);
                    }

                    var session = new CodexAppServerSession();
                    var hooks = new CodexActivityHookSetupService(new CodexHookConfigurationManager(), session);
                    var recovery = new LocalActivityRecovery(CodexHomeDirectory.Resolve(), hooks);
                    var monitor = new CodexActivityMonitor(
                        new CodexActivityPipeSignalSource(),
                        new CodexTurnCompletionReader(session),
                        readLocalEvents: recovery.ReadAsync,
                        readStateReader: new CodexReadStateReader(session),
                        reminderStore: new ActivityReminderStore(
                            System.IO.Path.Combine(AppPaths.LocalDataDirectory, "activity-reminders.json")),
                        readBridge: new ActivityBridgeReader().Read);
                    monitor.DiagnosticMessage += (_, message) => _logger.Info(message);
                    return new(monitor, hooks, new BridgeSessionMetadataReader(new CodexSessionMetadataReader(session)));
                }

                var activityPreference = usagePreviewEnabled ? null : new SessionActivityPreferenceStore();
                var sessionActivity = new WindowsSessionActivityPlugin(
                    CreateSessionActivity,
                    activityPreference is null ? null : activityPreference.Save,
                    usagePreviewEnabled ? null : () => CodexActivityHookSetupService.PrepareChange(
                        new CodexHookConfigurationManager(), ActivityHookChangeKind.Uninstall),
                    usagePreviewEnabled ? null : preview => CodexActivityHookSetupService.ApplyChange(
                        new CodexHookConfigurationManager(), preview));
                var manual = new RateLimitResetController(resetUseCase, () => timeFormat.Current);
                var plugins = BuiltInPlugins.Create(
                    _sections, usage.Quota, tokens,
                    manual, ReportError, sessionActivity);
                modules = TokenModules.From(plugins.Selection);
                plugins.SelectionChanged += () =>
                {
                    var next = TokenModules.From(plugins.Selection);
                    if (modules == next) return;
                    var keepChart = modules.Activity && next.Activity;
                    modules = next;
                    if (keepChart && TokenActivityMonitor.ChangeAnalysis(tokens, next.Analysis)) return;
                    // The last subscription stops the worker. Drop the in-memory
                    // index too. Otherwise reuse it after the previous run drains.
                    if (modules == default) local = null;
                    else tokens.Restart(default);
                };
                return new(usage, plugins, sessionActivity, activityPreference?.Load() ?? true,
                    manual, automatic, ReportError);
            }

            var antigravity = new AntigravityMonitor(path =>
            {
#if DEBUG || USAGE_PREVIEW
                if (usagePreviewEnabled) return _ => Task.FromResult(PreviewQuota());
#endif
                return new AntigravityUsageProvider(WindowsAntigravityLocator.Locate, path).ReadAsync;
            }, createTokens: usagePreviewEnabled ? null : static () => WindowsAntigravityTranscripts.Create().ReadUsage);
            _sources = new WindowsSources(initial,
                settings => usagePreviewEnabled || sourceStore.TrySave(settings),
                CreateCodex, () => usagePreviewEnabled || new AutoResetPreferenceStore().TryClearGrants(),
                antigravity, ReportError);
            var processPath = Environment.ProcessPath ??
                throw new InvalidOperationException("Cannot determine the widget executable path.");
            var startupRegistrationService = new StartupRegistrationService(
                processPath,
                usagePreviewEnabled ? new PreviewStartupRegistrationStore() : null);
            if (!startupRegistrationService.TryRefreshExecutablePathIfEnabled())
            {
                _logger.LogError("The Windows startup registration could not be refreshed.");
            }

            _themeController = new AppThemeController(
                this,
                new ThemePreferenceMonitor(
                    new ThemePreferenceStore(),
                    new WindowsThemeMonitor()),
                new AccentPaletteStore());

            _trayIcon = new TrayIconService(_themeController.SystemTheme);
            var window = new MainWindow(
                _closeState,
                _sources,
                timeFormat,
                _sections,
                new CodexCliLauncher(),
                new DisplayModeStore(),
                new WidgetDensityStore(),
                new ScrollBarPreferenceStore(),
                startupRegistrationService,
                _trayIcon,
                _themeController,
                language,
                _updates,
                usagePreviewEnabled ? null : new UpdatePreferenceStore());
            MainWindow = window;
            _clockMonitor = new SystemClockMonitor(() => Post(() =>
            {
                if (_disposed) return;
                _sources.Codex?.Automatic.Recheck();
                _sources.Antigravity.RecheckClock(window.ViewingAntigravity);
            }));
            window.Show();
            if (window.StartsInTaskbarIndicatorMode)
            {
                window.Hide();
            }

            _logger.Info("StellaTide started.");
            updateStarted?.Set();
            if (WindowsUpdateInstaller.ConsumeRollbackNotice())
            {
                System.Windows.MessageBox.Show(Strings.Get("Update_RolledBack"), Strings.Get("App_Name"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("Application startup failed.", ex);
            System.Windows.MessageBox.Show(
                Strings.Format("App_StartupFailure", AppPaths.LogDirectory),
                Strings.Get("App_Name"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

#if DEBUG || USAGE_PREVIEW
    private static AntigravityQuota PreviewQuota()
    {
        var now = DateTimeOffset.UtcNow;
        return new(
            [new("gemini-5h", AntigravityPeriod.FiveHours, .74, null, now.AddHours(2), false),
             new("gemini-weekly", AntigravityPeriod.Weekly, .86, null, now.AddDays(4), false)],
            [new("3p-5h", AntigravityPeriod.FiveHours, .42, null, null, false),
             new("3p-weekly", AntigravityPeriod.Weekly, .68, null, null, false)]);
    }
#endif

    protected override void OnExit(ExitEventArgs e)
    {
        _logger?.Info("StellaTide stopped.");
        Dispose(normalExit: e.ApplicationExitCode == 0);
        base.OnExit(e);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel)
        {
            _closeState.NotifySessionEnding();
        }
    }

    internal bool ShouldRestart(int exitCode) =>
        _closeState.ShouldRestart(exitCode, _updates?.Current.Phase ?? UpdatePhase.Idle);

    public void Dispose()
    {
        Dispose(normalExit: false);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool normalExit)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _trayIcon?.Dispose();
        _clockMonitor?.Dispose();
        try
        {
            Task.WhenAll(
                _sources?.DisposeAsync().AsTask() ?? Task.CompletedTask,
                _updates?.DisposeAsync().AsTask() ?? Task.CompletedTask).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            normalExit = false;
            _logger?.LogError($"Background shutdown error ({ex.GetType().Name}).");
        }
        _updateSource?.Dispose();
        normalExit &= _exceptionHandler?.HasUnhandledException != true;
        _exceptionHandler?.Dispose();
        _exceptionHandler = null;
        _themeController?.Dispose();
        _themeController = null;
        if (normalExit && _sections?.RetrySave() == false)
        {
            _logger?.LogError("Module preferences could not be saved for the next start.");
        }
        if (normalExit && _sources?.SaveForCleanExit() == false)
        {
            _logger?.LogError("Automatic reset preferences could not be restored for the next start.");
        }
        _singleInstanceGuard?.Dispose();
        _singleInstanceGuard = null;
    }
}
