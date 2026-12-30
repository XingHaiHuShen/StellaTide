using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Domain;
using StellaTide.Infrastructure.Settings;
using StellaTide.Localization;
using StellaTide.Views;
using StellaTide.Views.Controls;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

// Run on the settings test's STA with the same WPF Application and theme resources.
internal static class DetailedPluginChecks
{
    public static void Verify(string directory)
    {
        VerifyIndependentSource();
        VerifyFaultIsolation();
        VerifyBuiltIns(directory);
        VerifyWeeklyMargin();
        VerifyLiveCountdown();
    }

    internal static void VerifyModuleSaveFailure(string directory)
    {
        var path = Path.Combine(directory, "locked-modules.txt");
        var store = new DetailedViewSectionsStore(path);
        var enabled = new PluginSelection(16 | 8);
        Assert.True(store.TrySave(enabled));
        var modules = new WindowsModuleSelection(store);
        var disabled = enabled.WithEnabled(PluginOption.UsageAnalysis.Id, false);
        var fake = new UnusedProvider();
        var monitor = new UsageMonitor(fake);
        var resets = new RateLimitResetController(new RateLimitResetUseCase(fake, monitor), () => default);
        DetailedPluginCatalog CreateCodex() => BuiltInPlugins.Create(modules,
            new DataFeed<UsageWidgetViewModel>(UsageWidgetViewModel.Loading(), _ => Assert.Fail()),
            new DataFeed<TokenReadings>(default, _ => Assert.Fail()), resets, _ => Assert.Fail());
        try
        {
            // Both sources are enabled. A locked file cannot keep analysis running.
            var first = CreateCodex();
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                first.Select(disabled);
                Assert.Equal(disabled, first.Selection);
                Assert.True(modules.SaveFailed);
                Assert.Equal(new TokenModules(true, false), TokenModules.From(modules.Current));
                Assert.Equal(enabled, store.Load());
            }
            first.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Assert.True(modules.RetrySave());

            // With only Antigravity left, the switch uses the same session directly.
            modules.Select(enabled);
            var view = new SettingsView(ThemePreference.System, WidgetDensity.Compact,
                false, null, null, null,
                PluginOption.ForSource(QuotaSource.Antigravity), selection: modules.Current);
            view.ShowSources(new(false, true, QuotaSource.Antigravity), new(), false, false);
            view.ShowPluginPage();
            using var source = new HwndSource(new HwndSourceParameters("StellaTide module settings test")
            {
                WindowStyle = 0, Width = 640, Height = 420
            });
            view.Width = 298;
            view.Height = 160;
            source.RootVisual = view;
            view.UpdateLayout();
            view.SelectionChanged += selection =>
            {
                modules.Select(selection);
                view.ShowModuleSaveFailure(modules.SaveFailed);
            };
            view.RetryModuleSaveRequested += () => view.ShowModuleSaveFailure(!modules.RetrySave());
            Assert.Equal(Visibility.Collapsed, view.ModuleSaveWarning.Visibility);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var option = view.DetailedSectionOptions.Children.OfType<CheckBox>()
                    .Single(box => (int)box.Tag == PluginOption.UsageAnalysis.Id);
                ((IToggleProvider)new CheckBoxAutomationPeer(option)).Toggle();
                Assert.Equal(disabled, modules.Current);
                Assert.Equal(Visibility.Visible, view.ModuleSaveWarning.Visibility);
                Assert.True(view.RetryModuleSave.Focusable && view.RetryModuleSave.IsTabStop);
                VerifySaveWarningLayout(view);
                view.RetryModuleSave.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Visible, view.ModuleSaveWarning.Visibility);
                Assert.Equal(enabled, store.Load());

                // A new Codex catalog must see the current choice before the retry succeeds.
                var rebuilt = CreateCodex();
                Assert.Equal(disabled, rebuilt.Selection);
                rebuilt.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            view.RetryModuleSave.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Collapsed, view.ModuleSaveWarning.Visibility);
            Assert.Equal(disabled, new DetailedViewSectionsStore(path).Load());
            source.RootVisual = null;
        }
        finally
        {
            resets.DisposeAsync().AsTask().GetAwaiter().GetResult();
            monitor.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void VerifySaveWarningLayout(SettingsView view)
    {
        var culture = Strings.Current.Culture;
        try
        {
            foreach (var language in new[] { "en-US", "zh-CN" })
            {
                Strings.Current.SetCulture(CultureInfo.GetCultureInfo(language));
                view.UpdateLayout();
                var warning = Assert.IsType<TextBlock>(view.ModuleSaveWarning.Children[0]);
                Assert.Equal(Strings.Get("DetailPlugins_SaveFailed"), warning.Text);
                Assert.Equal(TextWrapping.Wrap, warning.TextWrapping);
                Assert.Equal(Strings.Get("DetailPlugins_RetrySave"), view.RetryModuleSave.Content);
                Assert.InRange(view.RetryModuleSave.ActualWidth, 1, view.ModuleSaveWarning.ActualWidth);
                Assert.True(view.SettingsScrollViewer.ScrollableHeight > 0);
                Assert.True(view.SettingsScrollViewer.VerticalOffset > 0);
                var retry = view.RetryModuleSave.TranslatePoint(new Point(), view.SettingsScrollViewer);
                Assert.InRange(retry.Y, 0, view.SettingsScrollViewer.ActualHeight - view.RetryModuleSave.ActualHeight + 1);
            }
        }
        finally { Strings.Current.SetCulture(culture); }
    }

    private static void VerifyWeeklyMargin()
    {
        var row = new UsageLimitRow { ShowWeeklyReference = true };
        var gap = Assert.IsType<Grid>(row.FindName("ReferenceGap"));
        var stripes = Assert.IsType<Border>(row.FindName("ReferenceStripes"));
        var reset = DateTimeOffset.UtcNow.AddDays(7);
        var cases = new[] { (0, 1, 300), (100, 99, 320), (25, 50, 240), (80, 30, 280), (50, 50, 260) };
        foreach (var (used, reference, width) in cases)
        {
            row.DataContext = new UsageLimitViewModel("Weekly", new UsageWindow("Weekly", used, 10_080, reset),
                includeWeeklyReference: true, now: reset.AddDays(-7d * (100 - reference) / 100));
            var size = new Size(width, 64);
            row.Measure(size);
            row.Arrange(new Rect(size));
            row.UpdateLayout();

            Assert.Equal(Visibility.Visible, gap.Visibility);
            Assert.Equal(width * Math.Abs(used - reference) / 100d, stripes.ActualWidth, 5);
            Assert.Equal(new CornerRadius(3), stripes.CornerRadius);
            var clip = Assert.IsType<RectangleGeometry>(gap.Clip);
            Assert.Equal(new Rect(gap.RenderSize), clip.Rect);
            Assert.Equal(stripes.CornerRadius.TopLeft, clip.RadiusX);
            Assert.Equal(stripes.CornerRadius.TopLeft, clip.RadiusY);
        }
    }

    private static void VerifyLiveCountdown()
    {
        using var source = new HwndSource(new HwndSourceParameters("StellaTide countdown")
        {
            WindowStyle = 0, Width = 380, Height = 100
        });
        var reset = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(3).AddHours(14));
        var window = new UsageWindow("Weekly", 25, 10_080, reset);
        var row = new UsageLimitRow
        {
            ShowLiveResetCountdown = true,
            DataContext = new UsageLimitViewModel("Weekly", window, TimeFormatPreference.TwentyFourHour)
        };
        source.RootVisual = row;
        Drain();
        Assert.True(row.IsCountingDown);
        var initial = row.ResetStatusLabel.Text;
        row.DataContext = new UsageLimitViewModel("Weekly", window, TimeFormatPreference.TwelveHour);
        Assert.NotEqual(initial, row.ResetStatusLabel.Text);

        foreach (var seconds in new[] { 61, 60, 59, 1, 3600, 5, 0 })
        {
            var now = reset.AddSeconds(-seconds);
            row.UpdateResetCountdown(now, timerTick: true);
            Assert.Equal(UsageTextFormatter.FormatReset(reset, now, TimeFormatPreference.TwelveHour, true),
                row.ResetStatusLabel.Text);
            Assert.Equal(seconds == 0, row.ResetDeadlineReached);
            Assert.Equal(seconds > 0, row.IsCountingDown);
        }

        row.Visibility = Visibility.Collapsed;
        row.Visibility = Visibility.Visible;
        Assert.False(row.ResetDeadlineReached);
        Assert.True(row.IsCountingDown);
        row.Visibility = Visibility.Collapsed;
        Assert.False(row.IsCountingDown);
        row.Visibility = Visibility.Visible;
        Assert.True(row.IsCountingDown);
        source.RootVisual = null;
        Drain();
        Assert.False(row.IsCountingDown);

        static void Drain() => System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle, () => { });
    }

    private static void VerifyIndependentSource()
    {
        var posts = new Queue<Action>();
        var errors = new List<Exception>();
        var sensor = new Sensor<Temperature>();
        var feed = new DataFeed<Temperature>(() => sensor, posts.Enqueue, errors.Add);
        var views = new List<ReadingView>();
        ReadingView CreateView()
        {
            var view = new ReadingView();
            views.Add(view);
            return view;
        }

        var current = new DetailedPluginDefinition(new(16, "Settings_GroupDisplay"),
            PluginSection.Bind(feed, CreateView, reading => reading));
        var trend = new DetailedPluginDefinition(new(32, "Settings_GroupDisplay"),
            PluginSection.Bind(feed, CreateView, reading => reading.Celsius));
        Assert.Throws<ArgumentException>(() => new DetailedPluginCatalog(default, _ => { }, errors.Add, current, current));
        Assert.Throws<ArgumentException>(() => new DetailedPluginCatalog(default, _ => { }, errors.Add,
            new DetailedPluginDefinition(new(64, "Settings_GroupDisplay"))));
        var saved = new List<PluginSelection>();
        var catalog = new DetailedPluginCatalog(new(16 | 32), saved.Add, errors.Add, current, trend);
        Assert.Equal([16, 32], catalog.Options.Select(option => option.Id));
        var host = new DetailedUsageView { DataContext = UsageWidgetViewModel.Loading() };
        var disabled = Assert.IsType<StackPanel>(host.FindName("AllDisabledPanel"));
        var noData = Assert.IsType<TextBlock>(host.FindName("NoDataMessage"));
        host.Attach(catalog);
        try
        {
            Assert.Empty(views);
            Assert.Equal(0, sensor.Starts);
            Assert.Equal(Visibility.Visible, disabled.Visibility);
            var opened = false;
            host.PluginSettingsRequested += (_, _) => opened = true;
            disabled.Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(opened);

            catalog.Select(new(32));
            var first = Assert.Single(views);
            Assert.Null(first.DataContext);
            Assert.Equal(Visibility.Visible, noData.Visibility);
            sensor.Send(new(20));
            posts.Dequeue()();
            Assert.Equal(new Temperature(20), first.DataContext);
            Assert.Equal(Visibility.Collapsed, noData.Visibility);

            catalog.Select(new(16));
            Assert.True(first.Disposed);
            Assert.Null(first.DataContext);
            Assert.Equal(20, views[1].DataContext);
            Assert.Equal(1, sensor.Starts);
            Assert.Equal(0, sensor.Stops);

            catalog.Select(default);
            catalog.RequestRefresh();
            Assert.Equal(1, sensor.Refreshes);
            Assert.Equal(new Temperature(20), views[2].DataContext);
            sensor.Send(new(21));
            catalog.Select(new(16 | 32));
            posts.Dequeue()();
            Assert.Equal(1, sensor.Stops);
            Assert.All(views, view =>
            {
                Assert.True(view.Disposed);
                Assert.Null(view.DataContext);
            });
            Assert.Equal(Visibility.Visible, disabled.Visibility);
            Assert.Equal(4, saved.Count);
            Assert.Empty(errors);
        }
        finally
        {
            host.Detach();
            catalog.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void VerifyFaultIsolation()
    {
        var errors = new List<Exception>();
        var feed = new DataFeed<int>(1, errors.Add);
        var broken = new ReadingView { FailOnDispose = true };
        var healthy = new ReadingView();
        var catalog = new DetailedPluginCatalog(default, _ => { }, errors.Add,
            new DetailedPluginDefinition(new(16, "Settings_GroupDisplay"),
                PluginSection.Bind(feed, () => throw new InvalidOperationException("create"), value => value)),
            new DetailedPluginDefinition(new(32, "Settings_GroupDisplay"),
                PluginSection.Bind(feed, () => broken, value =>
                    value == 1 ? value : throw new InvalidOperationException("project"))),
            new DetailedPluginDefinition(new(64, "Settings_GroupDisplay"),
                PluginSection.Bind(feed, () => healthy, value => value)));
        var host = new DetailedUsageView();
        host.Attach(catalog);
        try
        {
            Assert.Equal(1, broken.DataContext);
            feed.Publish(2);
            Assert.Null(broken.DataContext);
            Assert.Equal(Visibility.Collapsed, broken.Visibility);
            Assert.Equal(2, healthy.DataContext);
            Assert.Equal(Visibility.Visible, healthy.Visibility);
        }
        finally
        {
            host.Detach();
            catalog.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        Assert.True(healthy.Disposed);
        Assert.Equal(["create", "project", "dispose"], errors.Select(error => error.Message));
    }

    private static void VerifyBuiltIns(string directory)
    {
        var preferences = new DetailedViewSectionsStore(Path.Combine(directory, "detail-modules.txt"));
        var fake = new UnusedProvider();
        var monitor = new UsageMonitor(fake);
        var errors = new List<Exception>();
        var quota = new DataFeed<UsageWidgetViewModel>(UsageWidgetViewModel.Loading(), errors.Add);
        var tokens = new DataFeed<TokenReadings>(() => new Sensor<TokenReadings>(), post => post(), errors.Add);
        var catalog = BuiltInPlugins.Create(new WindowsModuleSelection(preferences), quota, tokens,
            new RateLimitResetController(new RateLimitResetUseCase(fake, monitor), () => TimeFormatPreference.Automatic),
            errors.Add);
        var host = new DetailedUsageView();
        var panel = Assert.IsType<StackPanel>(host.FindName("PluginHost"));
        var warning = Assert.IsType<StackPanel>(host.FindName("WarningHost"));
        host.Attach(catalog);
        try
        {
            var original = catalog.Selection;
            Assert.Equal([1, 2, 4, 8], catalog.Options.Select(option => option.Id));
            Assert.False(original.IsEnabled(PluginOption.UsageAnalysis.Id));
            Assert.Equal(4, panel.Children.Count);
            var overview = Assert.IsType<DetailedOverviewSection>(panel.Children[0]);
            var credits = Assert.IsType<DetailedCreditsAndLimitsSection>(panel.Children[1]);
            var chart = Assert.IsType<DetailedTokenActivitySection>(panel.Children[2]);
            var models = Assert.IsType<DetailedModelLimitsSection>(panel.Children[3]);
            Assert.Equal(Visibility.Collapsed, warning.Visibility);
            Assert.Equal(Visibility.Collapsed, chart.Visibility);

            // The first scan hasn't delivered anything yet. Analysis still offers a range picker.
            catalog.Select(original.WithEnabled(PluginOption.UsageAnalysis.Id, true));
            var analysis = Assert.IsType<DetailedUsageAnalysisSection>(panel.Children[3]);
            Assert.Equal(Visibility.Visible, analysis.Visibility);
            Assert.Same(models, panel.Children[4]);
            Assert.Same(tokens, catalog.Sections[2].Section.Feed);
            Assert.Same(tokens, catalog.Sections[3].Section.Feed);
            VerifyAnalysis(host, analysis, chart, tokens, catalog);
            catalog.Select(original);
            Assert.Null(analysis.DataContext);
            analysis.Period.IsChecked = true; // A retired control must not overwrite the next range.

            var day = new DateOnly(2030, 8, 31);
            tokens.Publish(ChartReading(day, 123) with { Source = QuotaSource.Antigravity });
            Assert.Null(chart.DataContext);
            tokens.Publish(ChartReading(day, 123));
            var activity = Assert.IsType<TokenActivityViewModel>(chart.DataContext);
            Assert.Equal(28, activity.DailyBars.Count);
            Assert.True(activity.DailyBars[^1].HasUsage);
            Assert.Equal(Visibility.Visible, chart.Visibility);
            quota.Publish(UsageWidgetViewModel.Error("offline"));
            Assert.Same(activity, chart.DataContext);
            VerifyHiddenChart(host, chart, tokens, catalog, day);

            var limit = new UsageWindow("Weekly limit", 35, 10080, null);
            var general = new UsageLimitBucket("general", "General", true, [limit], null, null, null, null);
            var model = general with { LimitId = "model", IsGeneral = false };
            var snapshot = new UsageSnapshot(
                new UsageRateLimits([general, model], "pro", new ResetCreditSummary(1, [])), DateTimeOffset.Now);
            var live = UsageWidgetViewModel.FromSnapshot(snapshot, limit);
            quota.Publish(live);
            Assert.Same(live, overview.DataContext);
            Assert.Same(live, credits.DataContext);
            Assert.Same(live, models.DataContext);
            quota.Publish(live.Stale("unavailable"));
            Assert.Null(credits.DataContext);
            Assert.Equal(Visibility.Collapsed, credits.Visibility);
            Assert.Equal(Visibility.Visible, models.Visibility);

            catalog.Select(original.WithEnabled(PluginOption.Overview.Id, false));
            Assert.Equal(Visibility.Visible, warning.Visibility);
            Assert.Same(chart, panel.Children[1]);
            catalog.Select(catalog.Selection.WithEnabled(PluginOption.CreditsAndLimits.Id, false));
            Assert.Same(chart, Assert.Single(panel.Children.Cast<FrameworkElement>()));
            Assert.Equal(catalog.Selection, preferences.Load());
            catalog.Replay();
            Assert.NotSame(activity, chart.DataContext);
            Assert.True(Assert.IsType<TokenActivityViewModel>(chart.DataContext).HasDailyUsage);
            tokens.Publish(default);
            Assert.Equal(Visibility.Visible, Assert.IsType<TextBlock>(host.FindName("NoDataMessage")).Visibility);
            catalog.Select(original);
            Assert.IsType<DetailedOverviewSection>(panel.Children[0]);
            Assert.Same(chart, panel.Children[2]);
            Assert.IsType<DetailedModelLimitsSection>(panel.Children[3]);

            catalog.Select(original.WithEnabled(PluginOption.TokenActivity.Id, false)
                .WithEnabled(PluginOption.UsageAnalysis.Id, true));
            Assert.Null(chart.DataContext);
            var remounted = Assert.IsType<DetailedUsageAnalysisSection>(panel.Children[2]);
            Assert.True(remounted.Today.IsChecked);
            Assert.Equal(Visibility.Visible, remounted.Visibility);
        }
        finally
        {
            host.Detach();
            catalog.DisposeAsync().AsTask().GetAwaiter().GetResult();
            monitor.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        Assert.Empty(panel.Children);
        Assert.Empty(errors);
    }

    private static TokenReadings ChartReading(DateOnly day, long count) =>
        new(new(count, null, null, null, null, [new(day, count)]), null);

    private static void VerifyAnalysis(DetailedUsageView host, DetailedUsageAnalysisSection section,
        DetailedTokenActivitySection chart, DataFeed<TokenReadings> tokens, DetailedPluginCatalog catalog)
    {
        using var source = new HwndSource(new HwndSourceParameters("StellaTide analysis test")
        {
            WindowStyle = 0, Width = 360, Height = 500
        });
        source.RootVisual = host;
        var original = Strings.Current.Culture;
        var selection = catalog.Selection;
        UsageAnalysisPresentation Current() =>
            Assert.IsType<UsageAnalysisPresentation>(section.AnalysisContent.DataContext);
        static void SelectRange(RadioButton button)
        {
            Assert.True(button.Focusable && button.IsTabStop);
            var peer = new RadioButtonAutomationPeer(button);
            Assert.IsAssignableFrom<ISelectionItemProvider>(peer.GetPattern(PatternInterface.SelectionItem)).Select();
        }

        try
        {
            var size = new Size(298, 500);
            section.Measure(size);
            section.Arrange(new Rect(size));
            section.UpdateLayout();
            Assert.True(section.Today.IsChecked);
            Assert.Equal(QuotaSource.Codex, Current().Source);
            Assert.Equal(UsageAnalysisRange.Today, Current().Range);
            Assert.Null(Current().HitFraction);
            Assert.Equal(Visibility.Hidden, section.HitProgress.Visibility);
            SelectRange(section.Period);
            Assert.Equal(UsageAnalysisRange.Last28Days, Current().Range);

            var today = DateOnly.FromDateTime(DateTime.Today);
            var snapshot = new UsageAnalysisSnapshot(QuotaSource.Codex, UsageAnalysisScope.Local, today,
            [
                new(today, TokenSourceProfile.Codex.Analyze(new(105000, 100000, 80000, 0, 5000, 1200), "gpt-6.3-astra")),
                new(today.AddDays(-9), TokenSourceProfile.Codex.Analyze(new(105000, 100000, 20000, 0, 5000, 1200), "gpt-6.3-astra"))
            ]);
            tokens.Publish(new(null, snapshot));
            Assert.Equal(.5, Current().HitFraction);
            Assert.Equal(Visibility.Visible, section.HitProgress.Visibility);
            Assert.Equal(.5, section.HitProgress.Value);
            SelectRange(section.Week);
            Assert.Equal(UsageAnalysisRange.Last7Days, Current().Range);
            Assert.Equal(.8, section.HitProgress.Value);
            Assert.Equal(8, section.MetricRows.Items.Count);
            Assert.Equal(selection, catalog.Selection);
            VerifyStableChart(chart, tokens, snapshot);
            Assert.True(section.Week.IsChecked);
            Assert.Equal(.8, Current().HitFraction);
            var title = Current().Title;
            var model = Assert.IsType<TokenActivityViewModel>(chart.ChartContent.DataContext);
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo("zh-CN"));
            catalog.Replay();
            var translated = Assert.IsType<TokenActivityViewModel>(chart.ChartContent.DataContext);
            Assert.NotEqual(model.DailyBars[^1].SourceText, translated.DailyBars[^1].SourceText);
            Assert.NotEqual(title, Current().Title);
            Assert.Equal(Current().WeekLabel, section.Week.Content);
            Assert.True(section.Week.IsChecked);
            Assert.Equal(.8, Current().HitFraction);

            tokens.Publish(new(null, snapshot with { Source = QuotaSource.Antigravity }));
            Assert.Null(Current().HitFraction);
            tokens.Publish(new(null, snapshot, QuotaSource.Antigravity));
            Assert.Null(Current().HitFraction);
            tokens.Publish(new(null, snapshot));
            Assert.Equal(.8, Current().HitFraction);
            tokens.Restart(default);
            Assert.Equal(UsageAnalysisRange.Last7Days, Current().Range);
            Assert.Null(Current().HitFraction);
            tokens.Publish(new(null, snapshot));

            host.Visibility = Visibility.Collapsed;
            tokens.Publish(default);
            Assert.Null(section.AnalysisContent.DataContext);
            host.Visibility = Visibility.Visible;
            Assert.Equal(UsageAnalysisRange.Last7Days, Current().Range);
            Assert.Null(Current().HitFraction);
        }
        finally
        {
            Strings.Current.SetCulture(original);
            source.RootVisual = null;
        }
    }

    private static void VerifyStableChart(DetailedTokenActivitySection chart, DataFeed<TokenReadings> tokens,
        UsageAnalysisSnapshot analysis)
    {
        var day = analysis.ThroughDate;
        var account = new TokenActivitySummary(123, null, null, null, null, [new(day, 0)]);
        TokenReadings Project(long count, UsageAnalysisSnapshot? details) =>
            TokenSourceProfile.Codex.Project(new(true, true), new(QuotaSource.Codex, [new(day, count)], details),
                day, account);

        tokens.Publish(Project(1, null));
        chart.UpdateLayout();
        var model = Assert.IsType<TokenActivityViewModel>(chart.ChartContent.DataContext);
        Assert.Equal(Strings.Get("Token_ChartSourceAccount"), model.DailyBars[^1].SourceText);
        var bars = Assert.IsType<StackPanel>(chart.ChartContent.Child).Children.OfType<ItemsControl>().First();
        Grid LastBar() => Assert.IsType<Grid>(VisualTreeHelper.GetChild(bars.ItemContainerGenerator.ContainerFromIndex(27), 0));
        var bar = LastBar();
        var tip = Assert.IsType<ToolTip>(bar.ToolTip);
        tip.PlacementTarget = bar;
        // An explicit account zero still wins while the local analysis changes.
        var next = Project(2, analysis);
        tokens.Publish(next);
        chart.UpdateLayout();
        Assert.Same(model, chart.ChartContent.DataContext);
        Assert.Same(bar, LastBar());
        Assert.Same(tip, LastBar().ToolTip);
        Assert.Same(model.DailyBars[^1], tip.Content);
        tip.PlacementTarget = null;

        chart.Resources["AccentDataBrush"] = Brushes.Orange;
        Assert.Same(Brushes.Orange, Assert.IsType<Border>(bar.Children[0]).Background);
        chart.Resources.Remove("AccentDataBrush");
        tokens.Publish(next with { Activity = next.Activity! with { LifetimeTokens = 456 } });
        Assert.Equal("456", Assert.Single(Assert.IsType<TokenActivityViewModel>(chart.ChartContent.DataContext).Metrics).Value);
        tokens.Publish(next with { Activity = next.Activity! with { WindowEndDate = day.AddDays(1) } });
        Assert.False(Assert.IsType<TokenActivityViewModel>(chart.ChartContent.DataContext).DailyBars[^1].HasUsage);
        tokens.Publish(next);
    }

    private static void VerifyHiddenChart(DetailedUsageView host, DetailedTokenActivitySection chart,
        DataFeed<TokenReadings> tokens, DetailedPluginCatalog catalog, DateOnly day)
    {
        var content = Assert.IsType<Border>(chart.Content);
        Assert.Null(content.DataContext);
        using var source = new HwndSource(new HwndSourceParameters("StellaTide chart test")
        {
            WindowStyle = 0, Width = 360, Height = 500
        });
        source.RootVisual = host;
        Assert.True(chart.IsVisible);
        var initial = Assert.IsType<TokenActivityViewModel>(content.DataContext);
        Assert.Same(chart.DataContext, initial);
        VerifyDailyToolTips(chart, initial, 298);

        var changes = 0;
        content.DataContextChanged += (_, _) => changes++;
        host.Visibility = Visibility.Collapsed;
        tokens.Publish(ChartReading(day, 123));
        host.Visibility = Visibility.Visible;
        Assert.Same(initial, content.DataContext);
        Assert.Equal(0, changes);
        host.Visibility = Visibility.Collapsed;
        tokens.Publish(ChartReading(day, 456));
        tokens.Publish(ChartReading(day, 789));
        catalog.Replay();
        Assert.Same(initial, content.DataContext);
        Assert.NotSame(initial, chart.DataContext);
        Assert.Equal(0, changes);
        host.Visibility = Visibility.Visible;
        Assert.Same(chart.DataContext, content.DataContext);
        Assert.Equal(1, changes);
        VerifyDailyToolTips(chart, Assert.IsType<TokenActivityViewModel>(content.DataContext), 360);
        tokens.Publish(ChartReading(day, 900));
        Assert.Equal(2, changes);
        host.Visibility = Visibility.Hidden;
        tokens.Publish(default);
        Assert.Null(content.DataContext);
        Assert.Equal(Visibility.Collapsed, chart.Visibility);
        tokens.Publish(ChartReading(day, 123));
        Assert.Null(content.DataContext);
        host.Visibility = Visibility.Visible;
        Assert.Same(chart.DataContext, content.DataContext);
        source.RootVisual = null;
    }

    private static void VerifyDailyToolTips(DetailedTokenActivitySection chart, TokenActivityViewModel model, double width)
    {
        // HwndSource sizes are physical pixels. Pin this child in DIPs so a high-DPI
        // parent layout cannot remeasure it to a much smaller width during UpdateLayout.
        chart.Width = width;
        chart.UseLayoutRounding = true;
        chart.UpdateLayout();
        var panel = Assert.IsType<StackPanel>(Assert.IsType<Border>(chart.Content).Child);
        var bars = panel.Children.OfType<ItemsControl>().First();
        Assert.Equal(28, bars.Items.Count);
        Assert.InRange(chart.ActualWidth, width - 1, width + 1);
        Assert.InRange(Math.Abs(Math.Min(280, panel.ActualWidth) - bars.ActualWidth), 0, 1);
        var template = Assert.IsType<DataTemplate>(chart.FindResource("DailyUsageTip"));
        for (var index = 0; index < bars.Items.Count; index++)
        {
            var container = bars.ItemContainerGenerator.ContainerFromIndex(index);
            var target = Assert.IsType<Grid>(VisualTreeHelper.GetChild(container, 0));
            Assert.False(target.Focusable);
            Assert.Equal(bars.ActualWidth / 28, target.ActualWidth, precision: 2);
            foreach (var offset in new[] { .1, target.ActualWidth - .1 })
            {
                var hit = target.TranslatePoint(new Point(offset, 1), bars);
                Assert.InRange(hit.X, 0, bars.ActualWidth);
                Assert.Same(target, bars.InputHitTest(hit));
            }
            var tip = Assert.IsType<ToolTip>(target.ToolTip);
            Assert.Same(template, tip.ContentTemplate);
            Assert.Null(tip.Content);
            tip.PlacementTarget = target;
            Assert.Same(model.DailyBars[index], tip.Content);
            tip.PlacementTarget = null;
            Assert.Null(tip.Content);
        }
        chart.ClearValue(FrameworkElement.WidthProperty);
        chart.ClearValue(FrameworkElement.UseLayoutRoundingProperty);
    }

    private sealed record Temperature(int Celsius);

    private sealed class ReadingView : TextBlock, IDisposable
    {
        public bool Disposed { get; private set; }
        public bool FailOnDispose { get; init; }
        public void Dispose()
        {
            Disposed = true;
            if (FailOnDispose)
            {
                throw new InvalidOperationException("dispose");
            }
        }
    }

    private sealed class Sensor<T> : IDataSource<T>
    {
        private Action<T>? _publish;
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public int Refreshes { get; private set; }

        public void Start(Action<T> publish)
        {
            _publish = publish;
            Starts++;
        }

        public void Send(T value) => _publish!(value);
        public void RequestRefresh() => Refreshes++;
        public ValueTask DisposeAsync()
        {
            Stops++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class UnusedProvider : IUsageProvider, IRateLimitResetConsumer
    {
        public event EventHandler? RateLimitsChanged { add { } remove { } }
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }
        public Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<RateLimitResetOutcome> ConsumeAsync(string? creditId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
