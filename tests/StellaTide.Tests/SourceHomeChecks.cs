using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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
    }

    private static void VerifyCodexPin()
    {
        var row = new UsageLimitRow();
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
        Click(pin);
        Assert.Empty(requests);

        row.DataContext = Limit(10_080);
        Assert.False(pin.IsPinned);
        Click(pin);
        Assert.Equal(DisplayedLimitPreference.Weekly, Assert.Single(requests));
        Assert.False(pin.IsPinned);
        UsageLimitRow.SetPinnedWindow(owner, DisplayedLimitPreference.Weekly);
        Assert.True(pin.IsPinned);
        UsageLimitRow.SetPinnedWindow(owner, null);
        Assert.False(pin.IsPinned);
        row.DataContext = Limit(60);
        Assert.Equal(Visibility.Collapsed, pin.Visibility);
        Click(pin);
        Assert.Single(requests);

        static UsageLimitViewModel Limit(long duration) =>
            new("Same label", new UsageWindow("Same label", 30, duration, null));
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
