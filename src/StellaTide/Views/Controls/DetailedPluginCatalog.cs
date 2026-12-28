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
        bool showsWarning = false,
        object? initial = null) => new()
        {
            Feed = feed,
            CreateView = createView,
            Subscribe = display =>
            {
                // An optional section can offer controls before the first asynchronous reading.
                if (initial is not null) display(initial);
                return feed.Subscribe(value =>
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
                });
            },
            Trailing = trailing,
            ShowsWarning = showsWarning
        };
}

internal sealed record DetailedPluginDefinition(PluginOption Option, params PluginSection[] Sections)
{
    public Func<bool>? HasOpenDialog { get; init; }
}

internal sealed class DetailedPluginCatalog : PluginCatalog
{
    private readonly DetailedPluginDefinition[] _plugins;

    public DetailedPluginCatalog(
        PluginSelection selection,
        Action<PluginSelection> save,
        Action<Exception> reportError,
        params DetailedPluginDefinition[] plugins)
        : base(selection, save, plugins.Select(plugin =>
            new PluginRegistration(plugin.Option, plugin.Sections.Select(section => section.Feed).ToArray())).ToArray())
    {
        ReportError = reportError;
        _plugins = plugins;
        Sections = plugins.SelectMany(plugin => plugin.Sections.Select(section => (plugin.Option.Id, Section: section)))
            .OrderBy(item => item.Section.Trailing)
            .ToArray();
    }

    public Action<Exception> ReportError { get; }
    public IReadOnlyList<(int Id, PluginSection Section)> Sections { get; }
    public bool HasOpenDialog => _plugins.Any(plugin => plugin.HasOpenDialog?.Invoke() == true);
}
