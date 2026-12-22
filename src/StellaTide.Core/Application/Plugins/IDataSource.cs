namespace StellaTide.Application.Plugins;

// A source owns one run. Start only schedules work. DisposeAsync cancels and drains it.
// The receiver may be called from a worker thread and must not block that thread.
internal interface IDataSource<out T> : IAsyncDisposable
{
    void Start(Action<T> publish);

    void RequestRefresh();
}
