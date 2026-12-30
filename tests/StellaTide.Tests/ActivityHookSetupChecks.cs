using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Infrastructure.Settings;
using StellaTide.Localization;
using StellaTide.Views;
using StellaTide.Views.Controls;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

// Shares the settings test's STA and resources. Keep the owner and a stalled
// status service alive while checking that neither retains an unloaded page.
internal static class ActivityHookSetupChecks
{
    internal static void Verify(AppThemeController theme)
    {
        using var source = new HwndSource(new HwndSourceParameters("StellaTide settings lifecycle")
        {
            WindowStyle = 0, Width = 360, Height = 550
        });
        var host = new ContentControl();
        var owner = new Window { Content = host, ShowInTaskbar = false, ShowActivated = false };
        var service = new ActivityStub();
        var culture = Strings.Current.Culture;
        var preference = theme.Preference;
        try
        {
            source.RootVisual = host;
            Assert.Same(owner, Window.GetWindow(host));
            var page = OpenAndDetach(host, service, theme);
            for (var pass = 0; pass < 3 && page.IsAlive; pass++)
            {
                Drain();
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.False(page.IsAlive);
            service.Pending.SetResult(new(ActivityHookSetupState.NotInstalled));
            Drain();
        }
        finally
        {
            source.RootVisual = null;
            owner.Close();
            Strings.Current.SetCulture(culture);
            theme.SetPreference(preference);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OpenAndDetach(ContentControl host, ActivityStub service, AppThemeController theme)
    {
        var page = new SettingsView(ThemePreference.Dark, WidgetDensity.Compact,
            DisplayedLimitPreference.FiveHour, true, false, service, service, service,
            PluginOption.ForSource(QuotaSource.Codex));
        host.Content = page;
        Drain();
        Assert.True(page.IsLoaded);
        page.ShowPluginPage();
        page.RefreshSessionMonitoring();
        Drain();
        Assert.Equal(0, service.Calls);
        page.RuntimeCategory.IsChecked = true;
        Drain();
        var setup = Assert.IsType<ActivityHookSetupControl>(page.ActivityDotsHost.Content);
        Assert.False(setup.IsVisible);
        Assert.Same(setup.DataContext, page.ActivityStatus.DataContext);
        Assert.Equal(1, service.Calls);
        setup.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        page.HookDetailsToggle.IsChecked = true;
        page.ShowPluginPage();
        Drain();
        page.RuntimeCategory.IsChecked = true;
        theme.SetPreference(ThemePreference.Light);
        Strings.Current.SetCulture(CultureInfo.GetCultureInfo("zh-CN"));
        Drain();
        Assert.True(setup.IsVisible);
        var active = Assert.IsType<ActivityHookSetupViewModel>(setup.DataContext);
        Assert.Equal(Strings.Get("Activity_Ready"), active.StatusLabel);
        Assert.True(active.StatusBrush.IsFrozen);
        Assert.Equal(1, service.Calls);

        SetMonitoring(false);
        var disabled = Assert.IsType<ActivityHookSetupControl>(page.ActivityDotsHost.Content);
        ClickAction(disabled, "Activity_RemoveHooks");
        var chinese = Assert.IsType<ActivityHookSetupViewModel>(disabled.DataContext).Description;
        Assert.Equal(Strings.Get(HookPositionConflictException.ResourceKey), chinese);
        Strings.Current.SetCulture(CultureInfo.GetCultureInfo("en-US"));
        Drain();
        var error = Assert.IsType<ActivityHookSetupViewModel>(disabled.DataContext);
        Assert.True(error.CanUninstall);
        Assert.Equal(Strings.Get(HookPositionConflictException.ResourceKey), error.Description);
        Assert.NotEqual(chinese, error.Description);
        Assert.Equal(1, service.Calls);

        SetMonitoring(true);
        Assert.Equal(2, service.Calls);
        var reenabled = Assert.IsType<ActivityHookSetupControl>(page.ActivityDotsHost.Content);
        Assert.Equal(error.Description, Assert.IsType<ActivityHookSetupViewModel>(reenabled.DataContext).Description);
        ClickAction(reenabled, "Common_CheckAgain");
        Assert.Equal(3, service.Calls);
        Assert.False(service.Request.IsCancellationRequested);
        host.Content = null;
        Drain();
        Assert.False(page.IsLoaded);
        Assert.True(service.Request.IsCancellationRequested);
        return new WeakReference(page);

        void SetMonitoring(bool enabled)
        {
            page.SessionMonitoringOption.IsChecked = enabled;
            page.SessionMonitoringOption.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Drain();
        }
    }

    private static void ClickAction(ActivityHookSetupControl setup, string key)
    {
        var actions = Assert.IsType<StackPanel>(setup.Content).Children.OfType<WrapPanel>().Single();
        var button = actions.Children.OfType<Button>().Single(b => Equals(b.Content, Strings.Get(key)));
        Assert.True(button.IsVisible);
        button.Dispatcher.Invoke(DispatcherPriority.Normal, () => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
    }

    private static void Drain() =>
        Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, () => { });

    private sealed class ActivityStub : ISessionActivityPlugin, IActivityHookSetupService, ICodexLauncher
    {
        public bool Enabled { get; private set; } = true;
        internal int Calls { get; private set; }
        internal CancellationToken Request { get; private set; }
        internal TaskCompletionSource<ActivityHookSetupStatus> Pending { get; } = new();

        public Task<ActivityHookSetupStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            Request = cancellationToken;
            return ++Calls switch
            {
                1 => Task.FromResult(new ActivityHookSetupStatus(ActivityHookSetupState.Active)),
                2 => Task.FromResult(new ActivityHookSetupStatus(ActivityHookSetupState.Error, "stale translation")
                {
                    DetailResourceKey = HookPositionConflictException.ResourceKey
                }),
                _ => Pending.Task
            };
        }

        public Task SetEnabledAsync(bool enabled, bool remember = true)
        {
            Enabled = enabled;
            return Task.CompletedTask;
        }

        public ActivityHookChangePreview PrepareChange(ActivityHookChangeKind kind) => throw new HookPositionConflictException();
        public void ApplyChange(ActivityHookChangePreview preview) => throw new NotSupportedException();
        public void OpenInteractive() => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
