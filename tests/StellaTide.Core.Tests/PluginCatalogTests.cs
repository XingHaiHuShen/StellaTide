using System.Globalization;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Localization;

namespace StellaTide.Tests;

public sealed class PluginCatalogTests
{
    [Fact]
    public void BuiltInOptionsKeepThePersistedIdsAndLocalizedTitles()
    {
        PluginOption[] options =
            [PluginOption.Overview, PluginOption.CreditsAndLimits, PluginOption.TokenActivity, PluginOption.UsageAnalysis];
        Assert.Equal([1, 2, 4, 8], options.Select(option => option.Id));
        foreach (var option in options)
        {
            var key = option.TitleResourceKey;
            var english = Strings.GetForCulture(key, CultureInfo.GetCultureInfo("en-US"));
            var chinese = Strings.GetForCulture(key, CultureInfo.GetCultureInfo("zh-CN"));
            Assert.NotEqual(key, english);
            Assert.NotEqual(english, chinese);
        }
    }

    [Fact]
    public void EachSourceExplicitlyDeclaresTheModulesExposedByBothHosts()
    {
        Assert.Equal([1, 2, 4, 8], PluginOption.ForSource(QuotaSource.Codex).Select(option => option.Id));
        Assert.Equal([1, 4, 8], PluginOption.ForSource(QuotaSource.Antigravity).Select(option => option.Id));
        Assert.Throws<ArgumentOutOfRangeException>(() => PluginOption.ForSource((QuotaSource)999));
        foreach (var source in Enum.GetValues<QuotaSource>())
        {
            var only = SourcePreferences.NewInstall.Enable(source, true);
            var options = PluginOption.ForSource(source);
            Assert.Equal(options.Count, options.Select(option => option.Id).Distinct().Count());
            foreach (var option in options)
            {
                Assert.True(PluginOption.IsAvailable(option.Id, only));
                Assert.False(PluginOption.IsAvailable(option.Id, SourcePreferences.NewInstall));
                Assert.True(PluginOption.IsAvailable(option.Id, new(true, true)));
            }
        }
        Assert.False(PluginOption.IsAvailable(PluginOption.CreditsAndLimits.Id, new(false, true)));
        Assert.False(PluginOption.CreditsAndLimits.IsShared);
        Assert.True(PluginOption.TokenActivity.IsShared);
        Assert.True(PluginOption.UsageAnalysis.IsShared);
    }

    [Fact]
    public void UsageAnalysisRequiresOptInEvenIfActivityWasPreviouslyDisabled()
    {
        for (int mask = 0; mask <= 7; mask++)
        {
            var original = new PluginSelection(mask);
            var id = PluginOption.UsageAnalysis.Id;
            Assert.False(original.IsEnabled(id));
            var selected = original.WithEnabled(id, true);
            Assert.True(selected.IsEnabled(id));
            Assert.Equal(mask | 8, selected.DisabledMask);
            Assert.Equal(selected, selected.WithEnabled(id, true));
            Assert.Equal(original, selected.WithEnabled(id, false));
            foreach (var previous in new[] { 1, 2, 4 })
            {
                Assert.Equal((mask & previous) == 0, selected.IsEnabled(previous));
                Assert.True(selected.WithEnabled(previous, false).IsEnabled(id));
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void SelectionAndRegistrationRejectInvalidIds(int id)
    {
        var selection = default(PluginSelection);
        Assert.Throws<ArgumentOutOfRangeException>(() => selection.IsEnabled(id));
        Assert.Throws<ArgumentOutOfRangeException>(() => selection.WithEnabled(id, false));
        Assert.Throws<ArgumentException>(() => new PluginCatalog(selection, _ => { },
            new PluginRegistration(new(id, "Test"), new Feed())));
    }

    [Fact]
    public void EachRegistrationNeedsAnIndependentIdAndAFeed()
    {
        var option = PluginOption.Overview;
        var registration = new PluginRegistration(option, new Feed());
        Assert.Throws<ArgumentException>(() => new PluginCatalog(default, _ => { }, registration, registration));
        Assert.Throws<ArgumentException>(() => new PluginCatalog(default, _ => { }, new PluginRegistration(option)));
    }

    [Fact]
    public async Task OnlyRegisteredFlagsChangeAndEachChangeIsSavedBeforeDelivery()
    {
        var saved = new List<PluginSelection>();
        var received = new List<PluginSelection>();
        await using var catalog = new PluginCatalog(new(14), saved.Add,
            new PluginRegistration(PluginOption.Overview, new Feed()));
        catalog.SelectionChanged += () =>
        {
            Assert.Equal(catalog.Selection, saved[^1]);
            received.Add(catalog.Selection);
        };
        Assert.Same(PluginOption.Overview, Assert.Single(catalog.Options));
        catalog.Select(new(1));
        catalog.Select(new(1));
        catalog.Select(default);
        Assert.Equal([new PluginSelection(15), new PluginSelection(14)], saved);
        Assert.Equal(saved, received);
    }

    [Fact]
    public async Task ThrowingSaveCallbackPreservesTheActiveSelection()
    {
        await using var catalog = new PluginCatalog(default, _ => throw new IOException(),
            new PluginRegistration(PluginOption.Overview, new Feed()));
        var notified = false;
        catalog.SelectionChanged += () => notified = true;
        Assert.Throws<IOException>(() => catalog.Select(new(1)));
        Assert.Equal(default, catalog.Selection);
        Assert.False(notified);
    }

    [Fact]
    public async Task SharedFeedsRefreshReplayAndStopOncePerHost()
    {
        var shared = new Feed();
        var other = new Feed();
        await using (var catalog = new PluginCatalog(default, _ => { },
            new PluginRegistration(PluginOption.Overview, shared),
            new PluginRegistration(PluginOption.CreditsAndLimits, shared, other, shared)))
        {
            catalog.RequestRefresh();
            catalog.Replay();
        }
        Assert.All(new[] { shared, other }, feed =>
            Assert.Equal((1, 1, 1), (feed.Refreshes, feed.Replays, feed.Stops)));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(7, true)]
    [InlineData(8, true)]
    [InlineData(15, false)]
    public async Task SessionsFollowHostConsentIndependentlyOfHomeModules(int mask, bool enabled)
    {
        var sessions = new Sessions();
        var saves = new List<PluginSelection>();
        await using (var catalog = new PluginCatalog(new(mask), saves.Add,
            new PluginRegistration(PluginOption.Overview, new Feed())) { SessionActivity = sessions })
        {
            Assert.False(sessions.Enabled);
            Assert.Single(catalog.Options);
            await catalog.StartSessionActivityAsync(enabled);
            Assert.Equal(enabled, sessions.Enabled);
            Assert.Equal(enabled ? 1 : 0, sessions.Calls);
            Assert.Empty(sessions.Saved);
            catalog.Select(new(~mask));
            catalog.Replay();
            catalog.RequestRefresh();
            Assert.Equal(enabled, sessions.Enabled);
            Assert.Equal(mask ^ 1, Assert.Single(saves).DisabledMask);
            await catalog.SessionActivity.SetEnabledAsync(!enabled);
            Assert.Equal(!enabled, Assert.Single(sessions.Saved));
            Assert.Single(saves);
            Assert.False(sessions.Closed);
        }
        Assert.True(sessions.Closed);
    }

    private sealed class Sessions : ISessionActivityPlugin
    {
        public bool Enabled { get; private set; }
        internal int Calls { get; private set; }
        internal List<bool> Saved { get; } = [];
        internal bool Closed { get; private set; }
        public Task SetEnabledAsync(bool enabled, bool remember = true)
        {
            Calls++;
            Enabled = enabled;
            if (remember) Saved.Add(enabled);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            Closed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Feed : IDataFeed
    {
        public int Refreshes, Replays, Stops;
        public void RequestRefresh() => Refreshes++;
        public void Replay() => Replays++;
        public ValueTask DisposeAsync()
        {
            Stops++;
            return ValueTask.CompletedTask;
        }
    }
}
