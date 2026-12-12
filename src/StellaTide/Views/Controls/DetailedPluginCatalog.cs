using System.Windows;
using StellaTide.Application.Plugins;

namespace StellaTide.Views.Controls;

// Project a typed reading into this section's own binding context. A null
// projection means the plugin is enabled but this section has no data yet.
internal sealed class PluginSection
{
    private PluginSection() { }

    public required IDataFeed Feed { get; init; }
    public required Func<FrameworkElement> CreateView { get; init; }
    public required Func<Action<object?>, IDisposable> Subscribe { get; init; }
    public bool Trailing { get; init; }
    public bool ShowsWarning { get; init; }

    public static PluginSection Bind<T>(
        DataFeed<T> feed,
        Func<FrameworkElement> createView,
        Func<T, object?> project,
        bool trailing = false,
        bool showsWarning = false) => new()
        {
            Feed = feed,
            CreateView = createView,
            Subscribe = display => feed.Subscribe(value =>
            {
                try
                {
                    display(project(value));
                }
                catch
                {
                    // Failed projections must not leave an old reading or action visible.
                    display(null);
                    throw;
                }
            }),
            Trailing = trailing,
            ShowsWarning = showsWarning
        };
}

internal sealed record DetailedPluginDefinition(PluginOption Option, params PluginSection[] Sections)
{
    public Func<bool>? HasOpenDialog { get; init; }
}

internal sealed class DetailedPluginCatalog : IAsyncDisposable
{
    private readonly Action<PluginSelection> _save;
    private readonly DetailedPluginDefinition[] _plugins;
    private readonly IDataFeed[] _feeds;

    public DetailedPluginCatalog(
        PluginSelection selection,
        Action<PluginSelection> save,
        Action<Exception> reportError,
        params DetailedPluginDefinition[] plugins)
    {
        var ids = new HashSet<int>();
        foreach (var plugin in plugins)
        {
            if (!int.IsPow2(plugin.Option.Id) || !ids.Add(plugin.Option.Id) || plugin.Sections.Length == 0)
            {
                throw new ArgumentException("Each plugin needs a unique positive bit and at least one section.", nameof(plugins));
            }
        }

        _save = save;
        ReportError = reportError;
        _plugins = plugins;
        Options = plugins.Select(plugin => plugin.Option).ToArray();
        Sections = plugins.SelectMany(plugin => plugin.Sections.Select(section => (plugin.Option.Id, Section: section)))
            .OrderBy(item => item.Section.Trailing)
            .ToArray();
        _feeds = Sections.Select(item => item.Section.Feed).Distinct().ToArray();
        Selection = selection;
    }

    public IReadOnlyList<PluginOption> Options { get; }
    public Action<Exception> ReportError { get; }
    public IReadOnlyList<(int Id, PluginSection Section)> Sections { get; }
    public PluginSelection Selection { get; private set; }
    public bool HasOpenDialog => _plugins.Any(plugin => plugin.HasOpenDialog?.Invoke() == true);
    public event Action? SelectionChanged;

    public void Select(PluginSelection selection)
    {
        if (Selection == selection)
        {
            return;
        }

        _save(selection);
        Selection = selection;
        SelectionChanged?.Invoke();
    }

    public void RequestRefresh()
    {
        foreach (var feed in _feeds)
        {
            feed.RequestRefresh();
        }
    }

    // Rebuild localized presentation from the current values, without new reads.
    public void Replay()
    {
        foreach (var feed in _feeds)
        {
            feed.Replay();
        }
    }

    public ValueTask DisposeAsync() =>
        new(Task.WhenAll(_feeds.Select(feed => feed.DisposeAsync().AsTask())));
}
