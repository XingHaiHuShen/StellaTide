using StellaTide.Application;
using StellaTide.Views;
using StellaTide.Views.Controls;

namespace StellaTide;

// The account, manual and automatic requests, subscribers, hooks and Bridge
// must share one lifetime. A disabled source has no run, even behind Settings.
internal sealed class WindowsCodexRun(
    UsagePresenter usage,
    DetailedPluginCatalog plugins,
    WindowsSessionActivityPlugin activity,
    bool startActivity,
    RateLimitResetController manual,
    AutoResetService automatic,
    Action<Exception> report) : IAsyncDisposable
{
    internal UsagePresenter Usage { get; } = usage;
    internal DetailedPluginCatalog Plugins { get; } = plugins;
    internal WindowsSessionActivityPlugin Activity { get; } = activity;
    internal AutoResetService Automatic { get; } = automatic;

    internal bool TryDisable(Func<bool> save) => manual.TryDisableSource(save);

    internal void Start()
    {
        _ = ObserveAsync(Plugins.StartSessionActivityAsync(startActivity));
        _ = ObserveAsync(Usage.StartAsync());
    }

    private async Task ObserveAsync(Task start)
    {
        try { await start.ConfigureAwait(false); }
        catch (Exception error) { report(error); }
    }

    public ValueTask DisposeAsync() => new(Task.WhenAll(
        Automatic.DisposeAsync().AsTask(),
        manual.DisposeAsync().AsTask(),
        Plugins.DisposeAsync().AsTask(),
        Usage.DisposeAsync().AsTask()));
}
