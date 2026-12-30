using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using StellaTide.Application;
using StellaTide.Localization;
using StellaTide.Views.ViewModels;

namespace StellaTide.Views.Controls;

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "WPF owns the control lifecycle; the Unloaded handler disposes the cancellation source.")]
public partial class ActivityHookSetupControl : System.Windows.Controls.UserControl
{
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(10);
    private readonly IActivityHookSetupService _setupService;
    private readonly ICodexLauncher _codexLauncher;
    private volatile CancellationTokenSource? _lifetime;
    private Window? _hostWindow;
    private ActivityHookSetupStatus? _lastStatus;
    private string? _errorMessage;
    private string? _errorResourceKey;
    private bool? _instructionCommandCopied;
    private bool _refreshInProgress;
    private bool _refreshTrustOnActivation;
    private bool _hooksRemoved;

    public ActivityHookSetupControl(
        IActivityHookSetupService setupService,
        ICodexLauncher codexLauncher,
        bool monitoring = true)
    {
        ArgumentNullException.ThrowIfNull(setupService);
        ArgumentNullException.ThrowIfNull(codexLauncher);
        _setupService = setupService;
        _codexLauncher = codexLauncher;
        InitializeComponent();
        Monitoring = monitoring;
        DataContext = Monitoring ? ActivityHookSetupViewModel.Loading() : ActivityHookSetupViewModel.Disabled();
        Loaded += ActivityHookSetupControlOnLoaded;
        Unloaded += ActivityHookSetupControlOnUnloaded;
    }

    internal bool Monitoring { get; }

    private async void ActivityHookSetupControlOnLoaded(object sender, RoutedEventArgs e)
    {
        // A collapsed child can receive Loaded again when its presenter becomes visible.
        if (_lifetime is not null) return;
        _lifetime = new CancellationTokenSource();
        Strings.Current.PropertyChanged += StringsOnPropertyChanged;
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null)
        {
            _hostWindow.Activated += HostWindowOnActivated;
            _hostWindow.Closed += HostWindowOnClosed;
        }

        if (Monitoring) await RefreshStatusAsync();
        else DataContext = ActivityHookSetupViewModel.Disabled(_hooksRemoved, _errorResourceKey);
    }

    private void ActivityHookSetupControlOnUnloaded(object sender, RoutedEventArgs e) =>
        Detach();

    private void HostWindowOnClosed(object? sender, EventArgs e) =>
        Detach();

    private void Detach()
    {
        if (_lifetime is not { } lifetime) return;
        _lifetime = null;
        _refreshInProgress = _refreshTrustOnActivation = false;
        Strings.Current.PropertyChanged -= StringsOnPropertyChanged;
        if (_hostWindow is not null)
        {
            _hostWindow.Activated -= HostWindowOnActivated;
            _hostWindow.Closed -= HostWindowOnClosed;
            _hostWindow = null;
        }

        lifetime.Cancel();
        lifetime.Dispose();
    }

    private async void HostWindowOnActivated(object? sender, EventArgs e)
    {
        if (_refreshTrustOnActivation && !_refreshInProgress)
        {
            _refreshTrustOnActivation = false;
            await RefreshStatusAsync();
        }
    }

    private async Task RefreshStatusAsync()
    {
        if (!Monitoring || _refreshInProgress || _lifetime is not { } lifetime)
        {
            return;
        }

        _refreshInProgress = true;
        _lastStatus = null;
        _errorMessage = null;
        _errorResourceKey = null;
        _instructionCommandCopied = null;
        DataContext = ActivityHookSetupViewModel.Loading();
        InstructionText.Text = string.Empty;
        InstructionText.Visibility = Visibility.Collapsed;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(StatusTimeout);
            var status = await _setupService.GetStatusAsync(timeout.Token).WaitAsync(timeout.Token);
            // Unload may run after the reply arrives but before the dispatcher resumes us.
            timeout.Token.ThrowIfCancellationRequested();
            _lastStatus = status;
            var viewModel = ActivityHookSetupViewModel.FromStatus(status);
            DataContext = viewModel;
            if (_refreshTrustOnActivation && !viewModel.CanOpenCodex)
            {
                _refreshTrustOnActivation = false;
            }
        }
        catch (OperationCanceledException)
        {
            if (_lifetime == lifetime) SetError(resourceKey: "Activity_StatusTimeout");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            if (_lifetime == lifetime) SetError(message: ex.Message);
        }
        finally
        {
            if (_lifetime == lifetime) _refreshInProgress = false;
        }
    }

    private async void RefreshButton_OnClick(object sender, RoutedEventArgs e) =>
        await RefreshStatusAsync();

    private async void InstallButton_OnClick(object sender, RoutedEventArgs e) =>
        await ReviewAndApplyAsync(ActivityHookChangeKind.Install);

    private async void UninstallButton_OnClick(object sender, RoutedEventArgs e) =>
        await ReviewAndApplyAsync(ActivityHookChangeKind.Uninstall);

    private async Task ReviewAndApplyAsync(ActivityHookChangeKind kind)
    {
        if (_lifetime is not { } lifetime || (!Monitoring && kind != ActivityHookChangeKind.Uninstall)) return;
        try
        {
            var preview = _setupService.PrepareChange(kind);
            if (preview.HasChanges)
            {
                var reviewWindow = new ActivityHookChangeReviewWindow(preview)
                {
                    Owner = Window.GetWindow(this)
                };
                if (reviewWindow.ShowDialog() != true || _lifetime != lifetime) return;
                _setupService.ApplyChange(preview);
            }

            if (Monitoring) await RefreshStatusAsync();
            else
            {
                _hooksRemoved = true;
                _errorResourceKey = null;
                DataContext = ActivityHookSetupViewModel.Disabled(removed: true);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            var key = ex is HookPositionConflictException ? HookPositionConflictException.ResourceKey : null;
            if (Monitoring) SetError(message: ex.Message, resourceKey: key);
            else
            {
                _errorResourceKey = key ?? "Activity_RemovalFailed";
                DataContext = ActivityHookSetupViewModel.Disabled(error: _errorResourceKey);
            }
        }
    }

    private void OpenCodexButton_OnClick(object sender, RoutedEventArgs e)
    {
        var commandCopied = TryCopyHooksCommand();
        _refreshTrustOnActivation = true;
        try
        {
            _codexLauncher.OpenInteractive();
            _instructionCommandCopied = commandCopied;
            SetInstructionText(commandCopied);
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            _refreshTrustOnActivation = false;
            SetError(message: ex.Message);
        }
    }

    private void StringsOnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != "Item[]" || _lifetime is null)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                _ = Dispatcher.BeginInvoke(
                    () => StringsOnPropertyChanged(sender, e));
            }

            return;
        }

        if (!Monitoring)
        {
            DataContext = ActivityHookSetupViewModel.Disabled(_hooksRemoved, _errorResourceKey);
            return;
        }

        DataContext = _lastStatus is not null
            ? ActivityHookSetupViewModel.FromStatus(_lastStatus)
            : _errorResourceKey is not null
                ? ActivityHookSetupViewModel.Error(Strings.Get(_errorResourceKey))
                : _errorMessage is not null
                    ? ActivityHookSetupViewModel.Error(
                        Strings.Format("Activity_SetupErrorDetail", _errorMessage))
                    : ActivityHookSetupViewModel.Loading();
        if (_instructionCommandCopied is { } commandCopied)
        {
            SetInstructionText(commandCopied);
        }
    }

    private void SetError(string? message = null, string? resourceKey = null)
    {
        _lastStatus = null;
        _errorMessage = message;
        _errorResourceKey = resourceKey;
        DataContext = ActivityHookSetupViewModel.Error(
            resourceKey is null
                ? Strings.Format("Activity_SetupErrorDetail", message!)
                : Strings.Get(resourceKey));
    }

    private void SetInstructionText(bool commandCopied)
    {
        InstructionText.Text = Strings.Get(
            commandCopied ? "Activity_CodexOpenCopied" : "Activity_CodexOpenType");
        InstructionText.Visibility = Visibility.Visible;
    }

    private static bool TryCopyHooksCommand()
    {
        try
        {
            System.Windows.Clipboard.SetText("/hooks");
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }
}
