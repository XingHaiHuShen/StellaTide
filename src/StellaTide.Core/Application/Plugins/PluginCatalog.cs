namespace StellaTide.Application.Plugins;

internal sealed record PluginRegistration(PluginOption Option, params IDataFeed[] Feeds);

// One catalog per host. Native sections subscribe when selected. The catalog
// owns the feeds, not the controls or the quota monitor shared with the shell.
internal class PluginCatalog : IAsyncDisposable
{
    private readonly Action<PluginSelection> _save;
    private readonly int _registered;
    private readonly IDataFeed[] _feeds;

    public PluginCatalog(
        PluginSelection selection,
        Action<PluginSelection> save,
        params PluginRegistration[] plugins)
    {
        foreach (var plugin in plugins)
        {
            var id = plugin.Option.Id;
            if (!int.IsPow2(id) || (_registered & id) != 0 || plugin.Feeds.Length == 0)
            {
                throw new ArgumentException("Each plugin needs a unique positive bit and at least one feed.", nameof(plugins));
            }
            _registered |= id;
        }

        _save = save;
        Selection = selection;
        Options = plugins.Select(plugin => plugin.Option).ToArray();
        _feeds = plugins.SelectMany(plugin => plugin.Feeds).Distinct<IDataFeed>(ReferenceEqualityComparer.Instance).ToArray();
    }

    public IReadOnlyList<PluginOption> Options { get; }
    public PluginSelection Selection { get; private set; }
    public event Action? SelectionChanged;

    public void Select(PluginSelection selection)
    {
        // A host with fewer sections must preserve flags it cannot display.
        selection = new((Selection.DisabledMask & ~_registered) | (selection.DisabledMask & _registered));
        if (Selection == selection) return;
        _save(selection);
        Selection = selection;
        SelectionChanged?.Invoke();
    }

    public void RequestRefresh()
    {
        foreach (var feed in _feeds) feed.RequestRefresh();
    }

    // Rebuild localized presentation from the current values, without new reads.
    public void Replay()
    {
        foreach (var feed in _feeds) feed.Replay();
    }

    public ValueTask DisposeAsync() =>
        new(Task.WhenAll(_feeds.Select(feed => feed.DisposeAsync().AsTask())));
}
