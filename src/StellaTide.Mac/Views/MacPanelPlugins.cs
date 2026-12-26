using StellaTide.Application.Plugins;
using StellaTide.Domain;

namespace StellaTide.Mac.Views;

// Main-thread owner of the popover's subscriptions. The menu bar still needs
// quota when every section is off, so this feed follows the existing monitor.
internal sealed class MacPanelPlugins : IAsyncDisposable
{
    private readonly DataFeed<IReadOnlyList<UsageWindow>> _quota;
    private UsageSnapshot? _published;
    private IDisposable? _subscription;
    private IReadOnlyList<UsageWindow>? _overview;

    internal PluginCatalog Catalog { get; }

    internal MacPanelPlugins(long disabledMask, Action<PluginSelection> save, Action<Exception> reportError)
    {
        _quota = new([], reportError);
        var selection = disabledMask is >= 0 and <= int.MaxValue ? new PluginSelection((int)disabledMask) : default;
        Catalog = new(selection, save, new PluginRegistration(PluginOption.Overview, _quota));
        Catalog.SelectionChanged += ApplySelection;
        ApplySelection();
    }

    internal void SetEnabled(int id, bool enabled)
    {
        if (Catalog.Options.Any(option => option.Id == id))
            Catalog.Select(Catalog.Selection.WithEnabled(id, enabled));
    }

    private void ApplySelection()
    {
        if (Catalog.Selection.IsEnabled(PluginOption.Overview.Id))
        {
            _subscription ??= _quota.Subscribe(windows => _overview = windows);
        }
        else
        {
            _subscription?.Dispose();
            _subscription = null;
            _overview = null;
        }
    }

    internal void Publish(UsageSnapshot? snapshot)
    {
        if (ReferenceEquals(_published, snapshot)) return;
        _published = snapshot;
        _quota.Publish(snapshot?.GeneralWindows ?? []);
    }

    // Project only for the visible home panel. Labels depend on the current
    // clock even when the latest reading hasn't changed.
    internal QuotaRow[]? Overview(DateTimeOffset now) =>
        _overview?.Select(window => QuotaRow.From(window, now)).ToArray();

    public ValueTask DisposeAsync()
    {
        Catalog.SelectionChanged -= ApplySelection;
        _subscription?.Dispose();
        _subscription = null;
        _published = null;
        _overview = null;
        return Catalog.DisposeAsync();
    }
}
