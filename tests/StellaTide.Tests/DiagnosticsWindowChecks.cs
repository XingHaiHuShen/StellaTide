using System.Windows;
using System.Windows.Controls;
using StellaTide.Diagnostics;
using StellaTide.Localization;
using StellaTide.Views;
using StellaTide.Views.Controls;

namespace StellaTide.Tests;

// Reuse the suite's single STA application and production theme. Construct the
// actual XAML, including the two AccentButton templates, without opening a CLI.
internal static class DiagnosticsWindowChecks
{
    internal static void Verify(SettingsView settings)
    {
        Assert.Equal("Run diagnostics", Assert.IsType<Button>(settings.FindName("RunDiagnostics")).Content);
        var service = new WindowsDiagnosticService(() => throw new InvalidOperationException(),
            () => throw new InvalidOperationException(), customCli: false);
        var window = new DiagnosticsWindow(service);
        try
        {
            var local = new WindowsDiagnosticReport(WindowsCliSource.Npm, false, false, WindowsProxySource.None,
                WindowsInstallKind.Portable, true, HookConfiguration.Configured);
            window.RenderResult(local);
            Assert.Equal(Visibility.Visible, window.Consent.Visibility);
            Assert.Equal(Visibility.Visible, window.Shortcut.Visibility);
            Assert.Equal(Strings.Get("Diagnostics_Check"), window.CheckButton.Content);
            Assert.IsType<AccentButton>(window.CheckButton);
            var ready = local with
            {
                Initialize = CheckResult.Ready, InitializeMs = 21, Quota = CheckResult.Ready, QuotaMs = 32,
                Weekly = true, HookTrust = HookTrust.Trusted, HookQuery = CheckResult.Ready, HooksMs = 7
            };
            window.RenderResult(ready);
            Assert.Equal(Visibility.Collapsed, window.Consent.Visibility);
            Assert.Contains(Strings.Get("Diagnostics_OnlyWeekly"), window.Help.Text, StringComparison.Ordinal);
            Assert.Contains(Strings.Get("Diagnostics_Delivery"), window.Help.Text, StringComparison.Ordinal);
            window.PreviewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Visible, window.ReportPreview.Visibility);
            Assert.Equal(ready.ToJson(), window.Json.Text);
            Assert.True(window.Json.IsReadOnly);
            window.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Visible, window.Checks.Visibility);
            Assert.Empty(window.Json.Text);

            window.RenderResult(ready with { HookTrust = HookTrust.Pending });
            Assert.Equal("Hooks.Pending", window.ErrorCode.Text);
            Assert.Equal(Strings.Get("Diagnostics_TrustHelp"), window.Help.Text);
            window.RenderResult(ready with { DisplayPreferences = DisplayPreferenceFiles.Unavailable, MultipleCli = true });
            Assert.Equal("Preferences.Unavailable", window.ErrorCode.Text);
            Assert.Contains(Strings.Get("Diagnostics_PreferencesHelp"), window.Help.Text, StringComparison.Ordinal);
            Assert.Contains(window.Rows.Items.Cast<StellaTide.Views.ViewModels.DiagnosticRow>(),
                row => row.Value.Contains(Strings.Get("Diagnostics_MultipleCli"), StringComparison.Ordinal));
            window.RenderResult(local with { CliSource = WindowsCliSource.Missing, Installation = WindowsInstallKind.Temporary });
            Assert.Equal(Visibility.Collapsed, window.Shortcut.Visibility);
            Assert.Equal(Strings.Get("Common_CheckAgain"), window.CheckButton.Content);
            Assert.Equal(Visibility.Collapsed, window.Consent.Visibility);
        }
        finally
        {
            window.Close();
        }
    }
}
