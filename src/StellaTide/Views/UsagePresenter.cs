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
    private readonly WindowsTimeFormat _timeFormat;
    private readonly Action<Action> _post;
    private DisplayedUsage _selection;
    private UsageSnapshot? _snapshot;
    private UsageRefreshError? _error;
    private bool _disposed;

    public UsagePresenter(
        UsageMonitor monitor,
        DisplayedLimitPreferenceStore limitStore,
        WindowsTimeFormat timeFormat,
        Action<Action> post,
        Action<Exception> reportError)
    {
        _monitor = monitor;
        _timeFormat = timeFormat;
        _post = post;
        _selection = DisplayedUsageSelector.Resolve(null, limitStore.Load());
        Quota = new DataFeed<UsageWidgetViewModel>(Current, reportError);
        _monitor.RefreshStarted += OnSyncing;
        _monitor.AccountChanged += OnAccountChanged;
        _monitor.SnapshotUpdated += OnSnapshot;
        _monitor.RefreshFailed += OnError;
    }

    public DataFeed<UsageWidgetViewModel> Quota { get; }
    public UsageWidgetViewModel Current { get; private set; } = UsageWidgetViewModel.Loading();
    // A different account may only report one window. Resolve the current
    // display from each reading, keeping the user's choice for the next one.
    public DisplayedLimitPreference DisplayedLimit => _selection.Effective;
    internal DisplayedLimitPreference PreferredLimit => _selection.Preferred;
    public bool FiveHourAvailable => _selection.HasFiveHour;
    internal bool WeeklyAvailable => _selection.HasWeekly;
    internal string Fallback => _selection.IsFallback
        ? UsageLabelLocalizer.Fallback(_selection.Window!, Strings.Current.Culture) : "";
    public bool IsSyncing { get; private set; }
    public bool IsLive => Current.HeadlineRemainingPercent.HasValue && _error is null && !IsSyncing;
    public string? TaskbarLabel { get; private set; }

    public Task StartAsync() => _monitor.StartAsync();
    public Task RefreshAsync() => _monitor.RefreshAsync();

    // The source and its window are saved as one preference before rendering.
    public void SetDisplayedLimit(DisplayedLimitPreference preference)
    {
        if (PreferredLimit == preference) return;
        _selection = DisplayedUsageSelector.Resolve(_snapshot, preference);
        Render();
    }

    public void Reformat()
    {
        if (_snapshot is null && _error is null)
        {
            var loading = UsageWidgetViewModel.Loading();
            Publish(IsSyncing ? loading.Syncing() : loading);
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

    private void OnAccountChanged()
    {
        // A switch or sign-out invalidates the previous reading even if the
        // next request fails. Other outages keep the last reading marked stale.
        if (!_monitor.IsAccountPending) return;
        _post(() =>
        {
            if (_disposed) return;
            IsSyncing = false;
            _snapshot = null;
            _selection = DisplayedUsageSelector.Resolve(null, PreferredLimit);
            _error = null;
            TaskbarLabel = null;
            Publish(UsageWidgetViewModel.Loading());
        });
    }

    private void OnSnapshot(UsageSnapshot snapshot) => _post(() =>
    {
        if (_disposed)
        {
            return;
        }

        IsSyncing = false;
        _snapshot = snapshot;
        _selection = DisplayedUsageSelector.Resolve(snapshot, PreferredLimit);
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

        var displayed = _selection.Window;
        TaskbarLabel = displayed?.Label;
        var model = UsageWidgetViewModel.FromSnapshot(snapshot, displayed, _timeFormat.Current);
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
        _monitor.AccountChanged -= OnAccountChanged;
        _monitor.SnapshotUpdated -= OnSnapshot;
        _monitor.RefreshFailed -= OnError;
        return _monitor.DisposeAsync();
    }
}
