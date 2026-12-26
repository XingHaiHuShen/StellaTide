using System.Windows;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Application.Updates;
using StellaTide.Domain;
using StellaTide.Infrastructure;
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
    private UsagePresenter? _usage;
    private AutoResetService? _autoReset;
    private SystemClockMonitor? _clockMonitor;
    private GitHubUpdateSource? _updateSource;
    private UpdateService? _updates;
    private DetailedPluginCatalog? _plugins;
    private readonly AppLanguageController _languageController;
    private bool _disposed;

    public App()
        : this(new AppLanguageController(new LanguagePreferenceStore()))
    {
    }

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
            var appServerSession = new CodexAppServerSession();
            var codexUsageProvider = new CodexUsageProvider(appServerSession);
            IUsageProvider usageProvider = codexUsageProvider;
            IRateLimitResetConsumer resetConsumer =
                new CodexRateLimitResetConsumer(
                    appServerSession,
                    new RateLimitResetAttemptStore());
            var usagePreviewEnabled = false;
#if DEBUG || USAGE_PREVIEW
            if (Program.IsUsagePreview(e.Args))
            {
                usagePreviewEnabled = true;
                var previewProvider = new PreviewUsageProvider(codexUsageProvider);
                usageProvider = previewProvider;
                resetConsumer = previewProvider;
                _logger.Info("Usage preview mode is active.");
            }
#endif
            var usageMonitor = new UsageMonitor(usageProvider);
            usageMonitor.DiagnosticMessage += (_, message) => _logger.Info(message);
            var resetUseCase = new RateLimitResetUseCase(resetConsumer, usageMonitor);
            _autoReset = new AutoResetService(usageMonitor, resetUseCase,
                usagePreviewEnabled ? null : new AutoResetPreferenceStore());
            _clockMonitor = new SystemClockMonitor(_autoReset.Recheck);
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

            _usage = new UsagePresenter(
                usageMonitor, new DisplayedLimitPreferenceStore(), new TimeFormatPreferenceStore(), Post, ReportError);

            IDataSource<TokenActivitySummary?> CreateTokenSource()
            {
                var localTokenUsage = new LocalTokenUsageSource(CodexHomeDirectory.Resolve(),
                    cachePath: System.IO.Path.Combine(AppPaths.LocalDataDirectory, "token-activity.cache"));
                var monitor = new TokenActivityMonitor(
                    static () => new CodexAccountTokenSource(new CodexAppServerSession()), localTokenUsage.ReadRecent,
                    usage: usageMonitor);
                monitor.DiagnosticMessage += (_, message) => _logger.Info(message);
                return monitor;
            }

            var tokens = usagePreviewEnabled
                ? new DataFeed<TokenActivitySummary?>(null, ReportError)
                : new DataFeed<TokenActivitySummary?>(CreateTokenSource, Post, ReportError);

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
            _plugins = BuiltInPlugins.Create(
                new DetailedViewSectionsStore(), _usage.Quota, tokens,
                new RateLimitResetController(resetUseCase, () => _usage.TimeFormat), ReportError, sessionActivity);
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
                _usage,
                _plugins,
                sessionActivity,
                new CodexCliLauncher(),
                new DisplayModeStore(),
                new WidgetDensityStore(),
                new ScrollBarPreferenceStore(),
                startupRegistrationService,
                _trayIcon,
                _themeController,
                _languageController,
                _autoReset,
                _updates,
                usagePreviewEnabled ? null : new UpdatePreferenceStore());
            MainWindow = window;
            // Loading reminders and Bridge snapshots can take longer than showing
            // the window. The catalog owns cancellation if the app exits meanwhile.
            _ = StartSessionActivityAsync(_plugins, activityPreference?.Load() ?? true);
            window.Show();
            if (window.StartsInTaskbarIndicatorMode)
            {
                window.Hide();
            }

            _logger.Info("StellaTide started.");
            WindowsUpdateInstaller.NotifyStarted();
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

    private async Task StartSessionActivityAsync(DetailedPluginCatalog plugins, bool enabled)
    {
        try
        {
            await plugins.StartSessionActivityAsync(enabled).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogError($"Session monitoring could not start ({ex.GetType().Name}).");
        }
    }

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
                _autoReset?.DisposeAsync().AsTask() ?? Task.CompletedTask,
                _updates?.DisposeAsync().AsTask() ?? Task.CompletedTask).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            normalExit = false;
            _logger?.LogError($"Background shutdown error ({ex.GetType().Name}).");
        }
        _updateSource?.Dispose();
        try
        {
            Task.WhenAll(
                _plugins?.DisposeAsync().AsTask() ?? Task.CompletedTask,
                _usage?.DisposeAsync().AsTask() ?? Task.CompletedTask).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            normalExit = false;
            _logger?.LogError($"Widget shutdown error ({ex.GetType().Name}).");
        }
        normalExit &= _exceptionHandler?.HasUnhandledException != true;
        _exceptionHandler?.Dispose();
        _exceptionHandler = null;
        _themeController?.Dispose();
        _themeController = null;
        if (normalExit && _autoReset?.SaveForCleanExit() == false)
        {
            _logger?.LogError("Automatic reset preferences could not be restored for the next start.");
        }
        _singleInstanceGuard?.Dispose();
        _singleInstanceGuard = null;
    }
}
