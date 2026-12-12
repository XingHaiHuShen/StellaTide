using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Domain;
using StellaTide.Infrastructure.Settings;
using StellaTide.Localization;
using StellaTide.Views.ViewModels;

namespace StellaTide.Views;

// The headline, compact view, tray and quota-based plugins use the same selection.
// Reformatting a cached reading must never turn a failed refresh back into a live one.
internal sealed class UsagePresenter : IAsyncDisposable
{
    private readonly UsageMonitor _monitor;
    private readonly DisplayedLimitPreferenceStore _limitStore;
    private readonly TimeFormatPreferenceStore _timeStore;
    private readonly Action<Action> _post;
    private UsageSnapshot? _snapshot;
    private UsageRefreshError? _error;
    private bool _disposed;

    public UsagePresenter(
        UsageMonitor monitor,
        DisplayedLimitPreferenceStore limitStore,
        TimeFormatPreferenceStore timeStore,
        Action<Action> post,
        Action<Exception> reportError)
    {
        _monitor = monitor;
        _limitStore = limitStore;
        _timeStore = timeStore;
        _post = post;
        DisplayedLimit = limitStore.Load();
        TimeFormat = timeStore.Load();
        Quota = new DataFeed<UsageWidgetViewModel>(Current, reportError);
        _monitor.RefreshStarted += OnSyncing;
        _monitor.SnapshotUpdated += OnSnapshot;
        _monitor.RefreshFailed += OnError;
    }

    public DataFeed<UsageWidgetViewModel> Quota { get; }
    public UsageWidgetViewModel Current { get; private set; } = UsageWidgetViewModel.Loading();
    public DisplayedLimitPreference DisplayedLimit { get; private set; }
    public TimeFormatPreference TimeFormat { get; private set; }
    public bool FiveHourAvailable => _snapshot is not null &&
        DisplayedUsageSelector.IsAvailable(_snapshot, DisplayedLimitPreference.FiveHour);
    public bool IsSyncing { get; private set; }
    public bool IsLive => Current.HeadlineRemainingPercent.HasValue && _error is null && !IsSyncing;
    public string? TaskbarLabel { get; private set; }

    public Task StartAsync() => _monitor.StartAsync();
    public Task RefreshAsync() => _monitor.RefreshAsync();

    public void SetDisplayedLimit(DisplayedLimitPreference preference)
    {
        DisplayedLimit = preference;
        _limitStore.Save(preference);
        Render();
    }

    public void SetTimeFormat(TimeFormatPreference preference)
    {
        TimeFormat = preference;
        _timeStore.Save(preference);
        Render();
    }

    public void UpdateLanguage()
    {
        if (_snapshot is null && _error is null)
        {
            Publish(UsageWidgetViewModel.Loading());
            _ = RefreshAsync();
            return;
        }

        Render();
    }

    private void OnSyncing() => _post(() =>
    {
        if (_disposed)
        {
            return;
        }

        IsSyncing = true;
        Publish(Current.Syncing());
    });

    private void OnSnapshot(UsageSnapshot snapshot) => _post(() =>
    {
        if (_disposed)
        {
            return;
        }

        IsSyncing = false;
        _snapshot = snapshot;
        _error = null;
        Render();
    });

    private void OnError(UsageRefreshError error) => _post(() =>
    {
        if (_disposed)
        {
            return;
        }

        IsSyncing = false;
        _error = error;
        Render();
    });

    private void Render()
    {
        if (_snapshot is not { } snapshot)
        {
            if (_error is not null)
            {
                TaskbarLabel = null;
                var offline = UsageWidgetViewModel.Error(_error.Format());
                Publish(IsSyncing ? offline.Syncing() : offline);
            }
            return;
        }

        var resolved = DisplayedUsageSelector.ResolvePreference(snapshot, DisplayedLimit);
        if (resolved != DisplayedLimit)
        {
            DisplayedLimit = resolved;
            _limitStore.Save(resolved);
        }

        var displayed = DisplayedUsageSelector.Select(snapshot, DisplayedLimit);
        TaskbarLabel = displayed?.Label;
        var model = UsageWidgetViewModel.FromSnapshot(snapshot, displayed, TimeFormat);
        if (_error is not null)
        {
            if (displayed is null)
            {
                model = UsageWidgetViewModel.Error(_error.Format());
            }
            else
            {
                TaskbarLabel = Strings.Get("Status_Stale");
                model = model.Stale(_error.Format());
            }
        }
        Publish(IsSyncing ? model.Syncing() : model);
    }

    private void Publish(UsageWidgetViewModel model)
    {
        Current = model;
        Quota.Publish(model);
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        _monitor.RefreshStarted -= OnSyncing;
        _monitor.SnapshotUpdated -= OnSnapshot;
        _monitor.RefreshFailed -= OnError;
        return _monitor.DisposeAsync();
    }
}
