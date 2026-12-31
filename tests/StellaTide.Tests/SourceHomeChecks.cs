using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Views.Controls;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

// Runs on the settings STA using the production theme and localized resources.
internal static class SourceHomeChecks
{
    internal static void Verify()
    {
        VerifyCodexPin();
        VerifyGroups();
        VerifyMessages();
        VerifyTokenModules();
    }

    private static void VerifyCodexPin()
    {
        var row = new UsageLimitRow { ShowWeeklyReference = true };
        var pin = Assert.IsType<UsagePinButton>(row.FindName("WindowPin"));
        var owner = new Border { Child = row };
        var requests = new List<DisplayedLimitPreference>();
        owner.AddHandler(UsageLimitRow.PinRequestedEvent, new RoutedEventHandler((_, e) =>
            requests.Add(Assert.IsType<UsagePinRequestedEventArgs>(e).Window)));

        // A model-specific row cannot become the general quota, even for a known duration.
        row.DataContext = Limit(300);
        Assert.Equal(Visibility.Collapsed, pin.Visibility);
        row.AllowPin = true;
        Assert.Equal(Visibility.Visible, pin.Visibility);
        UsageLimitRow.SetPinnedWindow(owner, DisplayedLimitPreference.FiveHour);
        Assert.True(pin.IsPinned);
        CheckAlignment();
        Click(pin);
        Assert.Empty(requests);

        row.DataContext = Limit(10_080);
        Assert.False(pin.IsPinned);
        CheckAlignment();
        Click(pin);
        Assert.Equal(DisplayedLimitPreference.Weekly, Assert.Single(requests));
        Assert.False(pin.IsPinned);
        UsageLimitRow.SetPinnedWindow(owner, DisplayedLimitPreference.Weekly);
        Assert.True(pin.IsPinned);
        CheckAlignment();
        UsageLimitRow.SetPinnedWindow(owner, null);
        Assert.False(pin.IsPinned);
        row.DataContext = Limit(60);
        Assert.Equal(Visibility.Collapsed, pin.Visibility);
        Click(pin);
        Assert.Single(requests);

        static UsageLimitViewModel Limit(long duration) =>
            new("Same label", new UsageWindow("Same label", 30, duration,
                duration == UsageWindow.WeeklyMinutes ? DateTimeOffset.Now.AddDays(5) : null),
                includeWeeklyReference: true);

        void CheckAlignment()
        {
            var size = new Size(308, 56);
            owner.Measure(size);
            owner.Arrange(new Rect(size));
            owner.UpdateLayout();
            var model = Assert.IsType<UsageLimitViewModel>(row.DataContext);
            var remaining = Assert.Single(Descendants<TextBlock>(row), t => t.Text == model.RemainingText);
            var footer = Assert.Single(Descendants<TextBlock>(row), t => t.Text == (model.WeeklyMarginText ?? model.UsedText));
            Assert.Equal(row.ActualWidth, Right(remaining), 5);
            Assert.Equal(Right(footer), Right(remaining), 5);
            Assert.True(Right(pin) <= remaining.TranslatePoint(new Point(), row).X);

            double Right(FrameworkElement item) => item.TranslatePoint(new Point(item.ActualWidth, 0), row).X;
        }
    }

    private static void VerifyGroups()
    {
        var view = new AntigravityUsageView();
        var choices = new List<(AntigravityGroup, DisplayedLimitPreference)>();
        view.PinRequested += (group, period) => choices.Add((group, period));
        var gemini = Assert.IsType<Expander>(view.FindName("Gemini"));
        var third = Assert.IsType<Expander>(view.FindName("ThirdParty"));
        var full = new AntigravityBucket("weekly", AntigravityPeriod.Weekly, 1, null,
            DateTimeOffset.Now.AddDays(3), false);
        var zero = new AntigravityBucket("five", AntigravityPeriod.FiveHours, 0, null, null, false);
        var count = full with { RemainingFraction = null, RemainingAmount = 0, ResetsAt = null };
        var quota = new AntigravityQuota([full, zero], [count]);
        var preferences = new SourcePreferences(true, true, QuotaSource.Antigravity);
        Render(quota);
        Assert.True(gemini.IsExpanded);
        Assert.False(third.IsExpanded);
        Render(new([], [count]));
        Assert.True(third.IsExpanded);
        third.IsExpanded = false;
        Render(new([], [count]), refreshing: true);
        Assert.False(third.IsExpanded);
        Render(quota);
        var five = Host("GeminiFiveHour");
        var weekly = Host("GeminiWeekly");
        Assert.False(weekly.Focusable);
        Assert.Equal(0, Find<ProgressBar>(five).Value);
        Assert.Equal(100, Find<ProgressBar>(weekly).Value);
        Assert.Equal(UsageLimitViewModel.CreateProgressBrush(0).Color,
            Assert.IsType<SolidColorBrush>(Find<ProgressBar>(five).Foreground).Color);
        Assert.True(Find<UsagePinButton>(five).IsPinned);
        Assert.False(Find<UsagePinButton>(weekly).IsPinned);
        Assert.Contains(AntigravityDisplay.PeriodName(full.Period),
            AutomationProperties.GetName(Find<UsagePinButton>(weekly)));
        Assert.Empty(choices);

        third.IsExpanded = true;
        Render(quota, refreshing: true);
        Assert.True(third.IsExpanded);
        Assert.Equal(Visibility.Collapsed, Assert.IsType<StackPanel>(view.FindName("Notice")).Visibility);
        var other = Host("ThirdPartyWeekly");
        Assert.Equal(Visibility.Collapsed, Assert.IsType<Grid>(Find<ProgressBar>(other).Parent).Visibility);
        Assert.Contains(Descendants<TextBlock>(other), text => text.Text == AntigravityDisplay.Value(count));
        Assert.Contains(Descendants<TextBlock>(other), text => text.Text == Strings.Get("Usage_ResetUnavailable"));
        Click(Find<UsagePinButton>(other));
        Assert.Equal((AntigravityGroup.ThirdParty, DisplayedLimitPreference.Weekly), Assert.Single(choices));
        Assert.False(Find<UsagePinButton>(other).IsPinned);

        Render(new([full], []));
        Assert.Equal(Visibility.Collapsed, five.Visibility);
        Assert.Equal(Visibility.Collapsed, third.Visibility);
        Assert.False(Find<UsagePinButton>(weekly).IsPinned);
        Assert.True(weekly.ActualWidth > 220);
        Assert.Equal(Visibility.Collapsed, Assert.IsType<StackPanel>(view.FindName("Notice")).Visibility);

        Render(new([zero with { Disabled = true, RemainingFraction = null }, full], []));
        Assert.Equal(Visibility.Collapsed, Find<UsagePinButton>(five).Visibility);
        Assert.Contains(Descendants<TextBlock>(five), text => text.Text == Strings.Get("SourceHome_Disabled"));
        Assert.Equal(Strings.Get("SourceHome_SelectAnother"), Assert.IsType<TextBlock>(view.FindName("Message")).Text);

        Render(new([], [count]));
        view.ResetView();
        Assert.True(third.IsExpanded);
        Assert.Equal(Visibility.Collapsed, gemini.Visibility);
        Render(quota);
        view.ResetView();
        Assert.True(gemini.IsExpanded);
        Assert.False(third.IsExpanded);

        var thirdOnly = new AntigravityQuota([zero with { Disabled = true }], [count]);
        Render(thirdOnly);
        Assert.False(gemini.IsExpanded);
        Assert.True(third.IsExpanded);
        gemini.IsExpanded = true;
        third.IsExpanded = false;
        Render(thirdOnly, refreshing: true);
        Assert.True(gemini.IsExpanded);
        Assert.False(third.IsExpanded);
        view.ResetView();
        Assert.False(gemini.IsExpanded);
        Assert.True(third.IsExpanded);
        Render(new([zero], [count]));
        Assert.True(gemini.IsExpanded);
        Assert.False(third.IsExpanded);
        gemini.IsExpanded = false;
        Render(quota, refreshing: true);
        Assert.False(gemini.IsExpanded);
        Assert.Single(choices);

        ContentControl Host(string name) => Assert.IsType<ContentControl>(view.FindName(name));

        void Render(AntigravityQuota reading, bool refreshing = false)
        {
            view.ShowReading(new(reading, Refreshing: refreshing), preferences, TimeFormatPreference.Automatic, true);
            var size = new Size(320, 390);
            view.Measure(size);
            view.Arrange(new Rect(size));
            view.UpdateLayout();
        }
    }

    private static void VerifyMessages()
    {
        var view = new AntigravityUsageView { HideScrollBars = true };
        var settings = Assert.IsType<Button>(view.FindName("OpenSettings"));
        var message = Assert.IsType<TextBlock>(view.FindName("Message"));
        var card = Assert.IsType<Border>(view.FindName("QuotaCard"));
        var prefs = new SourcePreferences(false, true, QuotaSource.Antigravity);
        var requests = 0;
        view.SettingsRequested += () => requests++;
        view.ShowReading(new(Refreshing: true), prefs, default, true);
        Assert.Equal(Strings.Get("SourceHome_Refresh"), message.Text);
        Assert.Equal(Visibility.Collapsed, settings.Visibility);
        view.ShowReading(new(new([], [])), prefs, default, true);
        Assert.Equal(Strings.Get("SourceHome_Empty"), message.Text);
        view.ShowReading(new(Error: AntigravityError.SignedOut), prefs, default, true);
        Assert.Equal(AntigravityDisplay.Problem(AntigravityError.SignedOut), message.Text);
        Assert.Equal(Visibility.Visible, settings.Visibility);
        Assert.Equal(Visibility.Collapsed, card.Visibility);
        view.ShowReading(new(), prefs, default, false);
        Assert.Equal(Strings.Get("SourceHome_OverviewOff"), message.Text);
        Assert.True(view.HideScrollBars);
        Assert.Equal(0, requests);
        Click(settings);
        Assert.Equal(1, requests);
    }

    private static void VerifyTokenModules()
    {
        var view = new AntigravityUsageView();
        var codex = new DetailedUsageAnalysisSection(QuotaSource.Codex);
        using var source = new HwndSource(new HwndSourceParameters("StellaTide source token test")
        {
            WindowStyle = 0, Width = 340, Height = 500
        });
        source.RootVisual = new StackPanel { Children = { view, codex } };
        var preferences = new SourcePreferences(false, true, QuotaSource.Antigravity);
        var bucket = new AntigravityBucket("gemini-5h", AntigravityPeriod.FiveHours, .5, null, null, false);
        var reading = new AntigravityReading(new([bucket], []));
        var today = DateOnly.FromDateTime(DateTime.Today);
        var snapshot = new UsageAnalysisSnapshot(QuotaSource.Antigravity, UsageAnalysisScope.Local, today,
            [new(today, TokenSourceProfile.Antigravity.Analyze(new(1200, 1000, 250, null, 200, null), null))]);
        var both = new TokenModules(true, true);
        var chartOnly = new TokenModules(true, false);
        var analysisOnly = new TokenModules(false, true);
        var tokens = TokenSourceProfile.For(QuotaSource.Antigravity).Project(both,
            new LocalTokenReading(QuotaSource.Antigravity, [new(today, 1200)], snapshot), today);
        codex.ShowReading(null);
        codex.Period.IsChecked = true;
        view.ShowReading(reading, preferences, default, true, analysisOnly);
        view.UpdateLayout();
        var section = Assert.IsType<DetailedUsageAnalysisSection>(view.AnalysisHost.Child);
        UsageAnalysisPresentation Current() =>
            Assert.IsType<UsageAnalysisPresentation>(section.AnalysisContent.DataContext);
        Assert.True(view.QuotaCard.IsVisible);
        Assert.True(section.Today.IsChecked);
        Assert.Null(Current().HitFraction);
        section.Week.IsChecked = true;
        Assert.True(codex.Period.IsChecked);

        view.ShowReading(reading, preferences, default, false, analysisOnly, tokens);
        Assert.Null(view.ActivityHost.Child);
        Assert.False(view.QuotaCard.IsVisible);
        Assert.False(view.Notice.IsVisible);
        Assert.Equal(QuotaSource.Antigravity, Current().Source);
        Assert.Equal(UsageAnalysisRange.Last7Days, Current().Range);
        Assert.Equal(.25, Current().HitFraction);
        Assert.Equal(Strings.Get("Analysis_AgyScope"), Current().ScopeNote);

        view.ShowReading(reading, preferences, default, true, both, tokens);
        view.UpdateLayout();
        var chart = Assert.IsType<DetailedTokenActivitySection>(view.ActivityHost.Child);
        var model = Assert.IsType<TokenActivityViewModel>(chart.ChartContent.DataContext);
        Assert.True(view.QuotaCard.IsVisible && chart.IsVisible && section.IsVisible);
        Assert.Equal(Strings.Get("Token_ChartSourceLocal"), chart.ChartScope.Text);
        Assert.Equal(28, model.DailyBars.Count);
        Assert.Equal(Strings.Get("Token_ChartSourceLocal"), model.DailyBars[^1].SourceText);
        Assert.Equal(3, model.Metrics.Count);
        Assert.Equal(TokenActivityPresentation.Metrics(tokens.Activity).Select(metric => metric.Value),
            model.Metrics.Select(metric => metric.Value));

        var refreshed = TokenSourceProfile.Antigravity.Project(both,
            new(QuotaSource.Antigravity, [new(today, 1200)], snapshot with { Days = [] }), today);
        view.ShowReading(reading, preferences, default, true, both, refreshed);
        Assert.Null(Current().HitFraction);
        Assert.Same(model, chart.ChartContent.DataContext);
        Assert.False(model.HasSameChart(new TokenActivityViewModel(refreshed.Activity!, QuotaSource.Codex)));

        view.ShowReading(new(Error: AntigravityError.SignedOut), preferences, default, true, both, tokens);
        Assert.True(view.Notice.IsVisible);
        Assert.True(chart.IsVisible);
        Assert.Same(model, chart.ChartContent.DataContext);
        Assert.True(section.IsVisible);
        Assert.Equal(.25, Current().HitFraction);
        var original = Strings.Current.Culture;
        try
        {
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo(original.Name == "zh-CN" ? "en-US" : "zh-CN"));
            view.ShowReading(reading, preferences, default, false, both, tokens);
            view.UpdateLayout();
            var translated = Assert.IsType<TokenActivityViewModel>(chart.ChartContent.DataContext);
            Assert.Equal(Strings.Get("Token_ChartSourceLocal"), chart.ChartScope.Text);
            Assert.NotEqual(model.DailyBars[^1].SourceText, translated.DailyBars[^1].SourceText);
            Assert.Equal(Strings.Get("Token_ChartSourceLocal"), translated.DailyBars[^1].SourceText);
            Assert.True(section.Week.IsChecked);
        }
        finally
        {
            Strings.Current.SetCulture(original);
        }

        view.Visibility = Visibility.Collapsed;
        view.ShowReading(reading, preferences, default, true, both, tokens with { Source = QuotaSource.Codex });
        Assert.Null(view.ActivityHost.Child);
        Assert.Null(chart.ChartContent.DataContext);
        view.Visibility = Visibility.Visible;
        Assert.Null(Current().HitFraction);
        Assert.True(section.Week.IsChecked);
        Assert.True(codex.Period.IsChecked);

        view.ShowReading(reading, preferences, default, false, chartOnly);
        Assert.Equal(Strings.Get("DetailPlugins_NoData"), view.Message.Text);
        Assert.Null(view.AnalysisHost.Child);
        Assert.Null(section.DataContext);
        view.ShowReading(reading, preferences, default, false, chartOnly, tokens);
        Assert.True(Assert.IsType<DetailedTokenActivitySection>(view.ActivityHost.Child).IsVisible);
        Assert.False(view.Notice.IsVisible);
        Assert.False(view.QuotaCard.IsVisible);
        Assert.Null(view.AnalysisHost.Child);

        var empty = TokenSourceProfile.For(QuotaSource.Antigravity).Project(chartOnly, new(QuotaSource.Antigravity, [], null), today);
        view.ShowReading(reading, preferences, default, false, chartOnly, empty);
        var emptyChart = Assert.IsType<DetailedTokenActivitySection>(view.ActivityHost.Child);
        var emptyModel = Assert.IsType<TokenActivityViewModel>(emptyChart.ChartContent.DataContext);
        Assert.Equal(28, emptyModel.DailyBars.Count);
        Assert.False(emptyModel.HasDailyUsage);
        Assert.Equal(3, emptyModel.Metrics.Count);
        Assert.All(emptyModel.Metrics, metric => Assert.Equal("—", metric.Value));

        view.ShowReading(reading, preferences, default, true, both, tokens);
        Assert.True(Assert.IsType<DetailedUsageAnalysisSection>(view.AnalysisHost.Child).Today.IsChecked);
        view.ShowReading(reading, SourcePreferences.Legacy, default, true, both, tokens);
        Assert.Null(view.ActivityHost.Child);
        Assert.Null(view.AnalysisHost.Child);
        source.RootVisual = null;
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static T Find<T>(DependencyObject root) where T : DependencyObject =>
        Assert.Single(Descendants<T>(root));

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T item) yield return item;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
}
