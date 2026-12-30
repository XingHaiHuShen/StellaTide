using System.Globalization;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Settings;
using StellaTide.Localization;
using StellaTide.Views;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

[Collection("Localization")]
public sealed class UsagePresenterTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("StellaTide.Tests.Presenter.");
    private readonly Queue<Action> _posts = new();
    private readonly WindowsTimeFormat _timeFormat;

    private DisplayedLimitPreferenceStore Limits => new(Path.Combine(_root.FullName, "limit.txt"));
    private TimeFormatPreferenceStore Clock => new(Path.Combine(_root.FullName, "clock.txt"));

    public UsagePresenterTests() => _timeFormat = new(Clock);

    [Fact]
    public async Task ExplicitSignOutClearsTheReadingAndPreferencesCannotRestoreIt()
    {
        var provider = new Provider();
        await using var presenter = Create(provider);
        await presenter.StartAsync();
        Dispatch();
        Assert.True(presenter.IsLive);

        provider.SignedOut = true;
        await presenter.RefreshAsync();
        // The tray and taskbar skip intermediate syncing updates. The moment
        // the cached quota is invalidated must reach both, even before OnError.
        _posts.Dequeue()();
        Assert.True(presenter.IsSyncing);
        _posts.Dequeue()();
        Assert.False(presenter.IsSyncing);
        Assert.Null(presenter.Current.HeadlineRemainingPercent);
        Dispatch();
        presenter.SetDisplayedLimit(DisplayedLimitPreference.Weekly);
        Assert.Null(presenter.Current.HeadlineRemainingPercent);
        Assert.Null(presenter.Current.ResetCredits);
        Assert.Null(presenter.TaskbarLabel);
        Assert.False(presenter.LimitSelection.HasFiveHour);
        provider.SignedOut = false;
        await presenter.RefreshAsync();
        Dispatch();
        Assert.True(presenter.IsLive);
        Assert.Equal(35, presenter.Current.HeadlineRemainingPercent);
    }

    [Fact]
    public async Task TemporaryWeeklyFallbackKeepsTheFiveHourChoiceForEveryConsumer()
    {
        File.WriteAllText(Path.Combine(_root.FullName, "limit.txt"), "five-hour");
        var provider = new Provider { WeeklyOnly = true };
        await using var presenter = Create(provider);
        UsageWidgetViewModel? published = null;
        using var subscription = presenter.Quota.Subscribe(value => published = value);

        await presenter.StartAsync();
        Assert.False(presenter.IsLive);
        Dispatch();

        Assert.True(presenter.IsLive);
        Assert.False(presenter.LimitSelection.HasFiveHour);
        Assert.Equal(DisplayedLimitPreference.Weekly, presenter.LimitSelection.Effective);
        Assert.Equal(DisplayedLimitPreference.FiveHour, Limits.Load());
        Assert.Equal("Weekly limit", presenter.TaskbarLabel);
        Assert.Equal(35d, presenter.Current.HeadlineRemainingPercent);
        Assert.Same(presenter.Current, published);

        _timeFormat.Select(TimeFormatPreference.TwelveHour);
        presenter.Reformat();
        Assert.Equal(DisplayedLimitPreference.FiveHour, Limits.Load());
        provider.WeeklyOnly = false;
        await presenter.RefreshAsync();
        Dispatch();
        Assert.Equal(DisplayedLimitPreference.FiveHour, presenter.LimitSelection.Effective);
        Assert.Equal("5h limit", presenter.TaskbarLabel);
        Assert.Equal(80d, presenter.Current.HeadlineRemainingPercent);
        Assert.Same(presenter.Current, published);
    }

    [Theory]
    [InlineData("zh-CN", 1440, "1 天限制")]
    [InlineData("en-US", 43200, "30d limit")]
    public async Task OtherPeriodUsesItsOwnDurationWithoutChangingTheSavedPreference(
        string language, long minutes, string label)
    {
        var previous = Strings.Current.Culture;
        try
        {
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo(language));
            var provider = new Provider { OtherMinutes = minutes };
            await using var presenter = Create(provider);
            await presenter.StartAsync();
            Dispatch();
            Assert.False(presenter.LimitSelection.HasWeekly);
            Assert.False(presenter.LimitSelection.HasFiveHour);
            Assert.Equal(DisplayedLimitPreference.MostConstrained, presenter.LimitSelection.Effective);
            Assert.Equal(DisplayedLimitPreference.FiveHour, presenter.LimitSelection.Preferred);
            Assert.Contains(label, presenter.Fallback);
            var model = new UsageLimitViewModel(label, new("Weekly limit", 40, minutes, null));
            Assert.Null(model.PinWindow);

            provider.OtherMinutes = null;
            await presenter.RefreshAsync();
            Dispatch();
            Assert.True(presenter.LimitSelection.HasWeekly);
            Assert.True(presenter.LimitSelection.HasFiveHour);
            Assert.Equal(DisplayedLimitPreference.FiveHour, presenter.LimitSelection.Effective);
            Assert.Empty(presenter.Fallback);
        }
        finally { Strings.Current.SetCulture(previous); }
    }

    [Fact]
    public async Task AnExplicitWindowDuringFallbackSurvivesRecoveryWithoutOverwritingTheLegacyFile()
    {
        var provider = new Provider { WeeklyOnly = true };
        await using var presenter = Create(provider);
        await presenter.StartAsync();
        Dispatch();
        presenter.SetDisplayedLimit(DisplayedLimitPreference.MostConstrained);
        provider.WeeklyOnly = false;
        await presenter.RefreshAsync();
        Dispatch();
        Assert.Equal(DisplayedLimitPreference.MostConstrained, presenter.LimitSelection.Effective);
        Assert.Equal(35d, presenter.Current.HeadlineRemainingPercent);
        Assert.False(File.Exists(Path.Combine(_root.FullName, "limit.txt")));
    }

    [Fact]
    public async Task LanguageSwitchDoesNotStartAReadWhileWaitingForTheFirstResult()
    {
        var provider = new Provider();
        await using var presenter = Create(provider);
        presenter.Reformat();
        Assert.Equal(0, provider.ReadCount);
        await presenter.StartAsync();
        _posts.Dequeue()();
        presenter.Reformat();
        Assert.True(presenter.IsSyncing);
        Dispatch();
        Assert.True(presenter.IsLive);
        Assert.Equal(1, provider.ReadCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRefreshKeepsCachedUsageAndHidesResetsAcrossPreferenceChanges(bool pushed)
    {
        var provider = new Provider();
        await using var presenter = Create(provider);
        await presenter.StartAsync();
        Dispatch();
        Assert.True(presenter.Current.HasResetCredits);

        provider.Fail = true;
        if (pushed)
        {
            provider.Notify();
        }
        else
        {
            await presenter.RefreshAsync();
        }
        Dispatch();
        AssertStale(presenter, 80);

        _timeFormat.Select(TimeFormatPreference.TwentyFourHour);
        presenter.Reformat();
        Assert.Equal(TimeFormatPreference.TwentyFourHour, Clock.Load());
        AssertStale(presenter, 80);
        presenter.SetDisplayedLimit(DisplayedLimitPreference.Weekly);
        AssertStale(presenter, 35);

        var original = Strings.Current.Culture;
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        var defaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        var defaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo("zh-CN"));
            var loading = UsageWidgetViewModel.Loading();
            Assert.Equal("Connecting…", loading.StatusText);
            Assert.Equal("等待同步", loading.UpdatedText);
            Assert.Equal("Syncing…", loading.Syncing().StatusText);
            var unavailable = UsageWidgetViewModel.Error("unavailable");
            Assert.Equal("Usage unavailable", unavailable.StatusText);
            Assert.Equal("点击刷新重试", unavailable.UpdatedText);
            presenter.Reformat();
            AssertStale(presenter, 35);
            Assert.Equal("更新失败 · 上次数据", presenter.TaskbarLabel);
            Assert.Equal(Strings.Format("Error_Unexpected", "unavailable"), presenter.Current.WarningText);
            Assert.Equal("更新于 14:05:32", presenter.Current.UpdatedText);
            Assert.Equal(2, provider.ReadCount);

            provider.Fail = false;
            await presenter.RefreshAsync();
            Dispatch();
            Assert.Equal("Pro · Synced", presenter.Current.StatusText);
            Assert.Equal("更新于 14:05:32", presenter.Current.UpdatedText);
        }
        finally
        {
            Strings.Current.SetCulture(original);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
            CultureInfo.DefaultThreadCurrentCulture = defaultCulture;
            CultureInfo.DefaultThreadCurrentUICulture = defaultUiCulture;
        }
    }

    [Fact]
    public async Task EmptyLimitsDoNotAdvertiseALiveReadingOrExposeResetActions()
    {
        var provider = new Provider();
        await using var presenter = Create(provider);
        await presenter.StartAsync();
        Dispatch();
        Assert.True(presenter.IsLive);
        provider.EmptyLimits = true;
        await presenter.RefreshAsync();
        Dispatch();

        Assert.False(presenter.IsLive);
        Assert.False(presenter.LimitSelection.HasFiveHour);
        Assert.Null(presenter.TaskbarLabel);
        Assert.Null(presenter.Current.HeadlineRemainingPercent);
        Assert.Null(presenter.Current.ResetCredits);
        Assert.Equal(Strings.Get("Status_NoLimits"), presenter.Current.WarningText);
    }

    [Fact]
    public async Task FirstReadFailureRecoversWhenProviderNotifies()
    {
        var provider = new Provider { Fail = true };
        await using var presenter = Create(provider);
        await presenter.StartAsync();
        Dispatch();
        Assert.False(presenter.IsLive);
        Assert.Null(presenter.TaskbarLabel);
        Assert.Equal(Strings.Get("Status_Offline"), presenter.Current.StatusText);
        Assert.True(presenter.Current.HasWarning);

        provider.Fail = false;
        provider.Notify();
        _posts.Dequeue()();
        Assert.True(presenter.IsSyncing);
        Assert.False(presenter.IsLive);
        Dispatch();
        Assert.True(presenter.IsLive);
        Assert.False(presenter.Current.HasWarning);
        Assert.True(presenter.Current.HasResetCredits);
        Assert.Equal("5h limit", presenter.TaskbarLabel);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownIgnoresAlreadyQueuedSuccessAndFailure(bool fail)
    {
        var provider = new Provider { Fail = fail };
        var presenter = Create(provider);
        var initial = presenter.Current;
        var published = new List<UsageWidgetViewModel>();
        using var subscription = presenter.Quota.Subscribe(published.Add);

        await presenter.StartAsync();
        Assert.NotEmpty(_posts);
        await presenter.DisposeAsync();
        Dispatch();

        Assert.Same(initial, Assert.Single(published));
        Assert.Same(initial, presenter.Current);
        Assert.False(presenter.IsSyncing);
    }

    private static void AssertStale(UsagePresenter presenter, double remaining)
    {
        Assert.False(presenter.IsLive);
        Assert.Equal("Update failed · last reading", presenter.Current.StatusText);
        Assert.Equal(Strings.Get("Status_Stale"), presenter.TaskbarLabel);
        Assert.Equal(remaining, presenter.Current.HeadlineRemainingPercent);
        Assert.True(presenter.Current.HasWarning);
        Assert.Null(presenter.Current.ResetCredits);
    }

    private UsagePresenter Create(Provider provider) => new(
        new UsageMonitor(provider), Limits, _timeFormat, _posts.Enqueue,
        error => throw new InvalidOperationException("Quota subscriber failed.", error));

    private void Dispatch()
    {
        while (_posts.TryDequeue(out var post))
        {
            post();
        }
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class Provider : IUsageProvider
    {
        public bool WeeklyOnly { get; set; }
        public long? OtherMinutes { get; set; }
        public bool EmptyLimits { get; set; }
        public bool Fail { get; set; }
        public bool SignedOut { get; set; }
        public int ReadCount { get; private set; }
        public event EventHandler? RateLimitsChanged;
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }
        public void Notify() => RateLimitsChanged?.Invoke(this, EventArgs.Empty);

        public Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default)
        {
            ReadCount++;
            if (SignedOut) throw new UsageSignInRequiredException("SignIn");
            if (Fail)
            {
                return Task.FromException<UsageSnapshot>(new InvalidOperationException("unavailable"));
            }

            var weekly = new UsageWindow("Weekly limit", 65, 10_080, null);
            UsageWindow[] windows = WeeklyOnly ? [weekly] : [new("5h limit", 20, 300, null), weekly];
            if (OtherMinutes is { } minutes) windows = [new($"{minutes}m limit", 40, minutes, null)];
            var bucket = new UsageLimitBucket("codex", "Codex", true, windows, null, null, null, null);
            return Task.FromResult(new UsageSnapshot(
                new UsageRateLimits(EmptyLimits ? [] : [bucket], "pro", new ResetCreditSummary(1, [])),
                new DateTimeOffset(2030, 8, 31, 14, 5, 32, TimeSpan.Zero)));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
