using System.ComponentModel;
using System.IO;
using System.Windows;
using StellaTide.Diagnostics;
using StellaTide.Infrastructure.Settings;
using StellaTide.Infrastructure.Windows;
using StellaTide.Localization;
using StellaTide.Views.ViewModels;

namespace StellaTide.Views;

internal partial class DiagnosticsWindow : Window
{
    private readonly WindowsDiagnosticService _service;
    private WindowsDiagnosticReport? _local;
    private WindowsDiagnosticReport? _report;
    private CancellationTokenSource? _check;
    private bool _closing;

    internal DiagnosticsWindow(WindowsDiagnosticService service)
    {
        _service = service;
        InitializeComponent();
    }

    // A separate WPF lifetime keeps diagnostics usable when normal startup fails.
    internal static int Run()
    {
        _ = new AppLanguageController(new LanguagePreferenceStore());
        var app = new System.Windows.Application();
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/StellaTide;component/Views/Resources/WidgetTheme.xaml", UriKind.Relative)
        });
        using var theme = new AppThemeController(app,
            new ThemePreferenceMonitor(new ThemePreferenceStore(), new WindowsThemeMonitor()),
            new AccentPaletteStore());
        return app.Run(new DiagnosticsWindow(new WindowsDiagnosticService()));
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e) => await RunCheckAsync(connect: false);

    private async void CheckOrCancel(object sender, RoutedEventArgs e)
    {
        if (_check is not null)
        {
            CancelCheck();
            return;
        }
        await RunCheckAsync(_report?.CanConnect == true);
    }

    private async Task RunCheckAsync(bool connect)
    {
        using var check = new CancellationTokenSource();
        _check = check;
        _report = null;
        PreviewButton.IsEnabled = false;
        Consent.Visibility = Help.Visibility = ErrorCode.Visibility = Visibility.Collapsed;
        Headline.Text = Strings.Get(connect ? "Diagnostics_Checking" : "Diagnostics_CheckingLocal");
        CheckButton.Content = Strings.Get("Common_Cancel");
        CheckButton.IsEnabled = connect;
        // A previous successful read must never be presented as the current attempt.
        if (_local is not null) Rows.ItemsSource = DiagnosticsViewModel.Create(_local).Rows;
        try
        {
            if (connect)
            {
                var result = await _service.CheckConnectionAsync(check.Token);
                check.Token.ThrowIfCancellationRequested();
                _report = result;
            }
            else
            {
                _local = _report = await _service.CheckLocalAsync(check.Token);
            }
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested)
        {
            _report = _local;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or Win32Exception or NotSupportedException)
        {
            Headline.Text = Strings.Get("Diagnostics_Error");
        }
        finally
        {
            _check = null;
        }
        if (_closing)
        {
            Close();
            return;
        }
        RenderResult(_report);
    }

    internal void RenderResult(WindowsDiagnosticReport? report)
    {
        _report = report;
        CheckButton.IsEnabled = true;
        PreviewButton.IsEnabled = report is not null;
        CheckButton.Content = Strings.Get(report?.CanConnect == true ? "Diagnostics_Check" : "Common_CheckAgain");
        ResultCard.Visibility = report is null ? Visibility.Collapsed : Visibility.Visible;
        if (report is null) return;
        var model = DiagnosticsViewModel.Create(report);
        Headline.Text = model.Title;
        Help.Text = model.Help;
        Help.Visibility = model.Help.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ErrorCode.Text = report.ErrorCode;
        ErrorCode.Visibility = report.ErrorCode is null ? Visibility.Collapsed : Visibility.Visible;
        Rows.ItemsSource = model.Rows;
        Consent.Visibility = report is { CanConnect: true, Initialize: null } ? Visibility.Visible : Visibility.Collapsed;
        Shortcut.Visibility = report.Installation is WindowsInstallKind.Managed or WindowsInstallKind.Portable
            && ShortcutStatus.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CancelCheck()
    {
        Headline.Text = Strings.Get("Diagnostics_Cancelling");
        CheckButton.IsEnabled = false;
        _check?.Cancel();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_check is null) return;
        // Let the read-only child exit before releasing the update gate.
        e.Cancel = true;
        _closing = true;
        CancelCheck();
    }

    private void ShowPreview(object sender, RoutedEventArgs e)
    {
        if (_report is null) return;
        Json.Text = _report.ToJson();
        Json.ScrollToHome();
        Checks.Visibility = SaveStatus.Visibility = Visibility.Collapsed;
        ReportPreview.Visibility = Visibility.Visible;
        BackButton.Focus();
    }

    private void ShowChecks(object sender, RoutedEventArgs e)
    {
        ReportPreview.Visibility = Visibility.Collapsed;
        Checks.Visibility = Visibility.Visible;
        Json.Clear();
        PreviewButton.Focus();
    }

    private void SaveReport(object sender, RoutedEventArgs e)
    {
        if (_report is null) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            DefaultExt = ".json", Filter = Strings.Get("Diagnostics_JSON") + " (*.json)|*.json",
            FileName = "StellaTide-WinCheck-" + Path.GetRandomFileName()[..8] + ".json",
            OverwritePrompt = false
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            _report.Save(dialog.FileName);
            SaveStatus.Text = Strings.Get("Diagnostics_Saved");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException or System.Security.SecurityException)
        {
            SaveStatus.Text = Strings.Get("Diagnostics_SaveError");
        }
        SaveStatus.Visibility = Visibility.Visible;
    }

    private void CreateShortcut(object sender, RoutedEventArgs e)
    {
        var created = WindowsDiagnostics.TryCreateDesktopShortcut();
        if (created) Shortcut.Visibility = Visibility.Collapsed;
        ShortcutStatus.Text = Strings.Get(created ? "Diagnostics_ShortcutCreated" : "Diagnostics_ShortcutFailed");
        ShortcutStatus.Visibility = Visibility.Visible;
    }
}
