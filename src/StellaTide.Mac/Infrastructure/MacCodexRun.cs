using StellaTide.Application;
using StellaTide.Mac.Views;

namespace StellaTide.Mac.Infrastructure;

// A run owns its own account and reading. A late callback from a retired
// provider can only update that retired run, never a replacement.
internal sealed class MacCodexRun
{
    private readonly Action _changed;
    private volatile Reading _reading = new();
    internal Reading Reading => _reading;
    internal MacUsageProvider Provider { get; }
    internal UsageMonitor Monitor { get; }
    internal MacResetHost Resets { get; }
    internal MacActivityController Activity { get; }

    internal MacCodexRun(Action changed, Action<bool> saveActivity, MacUsageProvider? provider = null,
        string? resetDirectory = null, Func<string?, MacActivityRuntime>? createActivity = null)
    {
        _changed = changed;
        Provider = provider ?? new();
        Activity = new(createActivity, saveActivity, awaitDiscovery: true);
        Activity.Changed += changed;
        Provider.ExecutableChanged += OnExecutableChanged;
        // Leave room for the independent version, handshake and probe deadlines.
        Monitor = new UsageMonitor(Provider, requestTimeout: TimeSpan.FromSeconds(40));
        Resets = new(Monitor, changed, resetDirectory, resetDirectory == null ? MacSourceStore.PrepareResets : null);
        Monitor.RefreshStarted += () => Publish(_reading with { Refreshing = true });
        Monitor.AccountChanged += () => Publish(new Reading());
        Monitor.SnapshotUpdated += snapshot => Publish(_reading.Success(snapshot, Provider.LastReport));
        Monitor.RefreshFailed += error => Publish(_reading.Failure(Provider.LastReport, error));
    }

    private void Publish(Reading reading)
    {
        _reading = reading;
        _changed();
    }

    private void OnExecutableChanged() => _ = Activity.SelectExecutableAsync(() => Provider.ActivityExecutable);

    internal void SelectExecutable(string? path) => Provider.SelectExecutable(path);

    internal void Start(MacPanelPlugins plugins, bool monitorSessions, string? selectedPath = null)
    {
        // Activity waits for discovery, not for the slower quota handshake.
        if (selectedPath != null) SelectExecutable(selectedPath);
        Resets.Start();
        MacLocalTokenUsageSource? local = null;
        plugins.StartTokens((modules, allowAccount) => new TokenActivityMonitor(QuotaSource.Codex, modules,
            allowAccount ? Provider.CreateAccountTokenSource : null, (local ??= new()).ReadUsage),
            _changed, () => local = null);
        _ = Monitor.StartAsync();
        _ = plugins.Catalog.StartSessionActivityAsync(monitorSessions);
    }

    internal void Refresh(MacPanelPlugins plugins, bool withTokens)
    {
        if (withTokens) plugins.RequestRefreshAfterQuota();
        Resets.Start();
        _ = Monitor.RefreshAsync();
    }

    internal async Task StopAsync(MacPanelPlugins plugins, bool clean, bool revoke)
    {
        Provider.ExecutableChanged -= OnExecutableChanged;
        Activity.Changed -= _changed;
        var controller = Resets.Detach();
        var drained = Task.WhenAll(controller?.StopAsync() ?? Task.CompletedTask,
            plugins.DisposeAsync().AsTask(), Monitor.DisposeAsync().AsTask());
        try { await drained.ConfigureAwait(false); }
        finally
        {
            // A failed plugin teardown must not strand the reset lease.
            if (controller?.Release(clean && drained.IsCompletedSuccessfully, revoke) == false)
                Console.Error.WriteLine("StellaTide · MAC_RESET_PREFERENCES");
        }
    }
}
