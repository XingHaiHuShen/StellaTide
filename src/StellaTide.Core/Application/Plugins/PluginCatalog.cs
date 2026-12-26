namespace StellaTide.Application.Plugins;

internal sealed record PluginRegistration(PluginOption Option, params IDataFeed[] Feeds);

// The listener works while every panel is closed. Its explicit preference and
// hook review belong to the host, never to the default-on home section mask.
internal interface ISessionActivityPlugin : IAsyncDisposable
{
    bool Enabled { get; }
    Task SetEnabledAsync(bool enabled, bool remember = true);
}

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
    public ISessionActivityPlugin? SessionActivity { get; init; }
    public PluginSelection Selection { get; private set; }
    public event Action? SelectionChanged;

    // Start only after the host owns the visible instance. Never persist a
    // default or start the listener in a hidden update candidate.
    public Task StartSessionActivityAsync(bool enabled) =>
        enabled && SessionActivity is { } plugin
            ? plugin.SetEnabledAsync(true, remember: false)
            : Task.CompletedTask;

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

    public ValueTask DisposeAsync()
    {
        var stops = _feeds.Select(feed => feed.DisposeAsync().AsTask());
        if (SessionActivity is { } plugin) stops = stops.Append(plugin.DisposeAsync().AsTask());
        return new(Task.WhenAll(stops));
    }
}
