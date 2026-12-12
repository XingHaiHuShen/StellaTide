namespace StellaTide.Application.Plugins;

internal interface IDataFeed : IAsyncDisposable
{
    void RequestRefresh();

    void Replay();
}

// The owner serializes subscriptions and rendering. Workers post values to that
// owner, so neither shutdown nor delivery needs a synchronous call to the UI.
internal sealed class DataFeed<T> : IDataFeed
{
    private readonly List<Subscription> _subscribers = [];
    private readonly Func<IDataSource<T>>? _createSource;
    private readonly Action<Action>? _post;
    private readonly Action<Exception> _reportError;
    private IDataSource<T>? _source;
    private Task _stopping = Task.CompletedTask;
    private T? _latest;
    private bool _hasValue;
    private volatile bool _disposed;

    // Values owned by the shell (e.g. the quota also shown in the tray).
    public DataFeed(T initialValue, Action<Exception> reportError)
    {
        _latest = initialValue;
        _hasValue = true;
        _reportError = reportError;
    }

    // Optional sources only live while at least one plugin subscribes.
    public DataFeed(
        Func<IDataSource<T>> createSource,
        Action<Action> post,
        Action<Exception> reportError)
    {
        _createSource = createSource;
        _post = post;
        _reportError = reportError;
    }

    public IDisposable Subscribe(Action<T> onValue)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var subscription = new Subscription(this, onValue);
        _subscribers.Add(subscription);
        if (_hasValue)
        {
            subscription.Deliver(_latest!);
        }
        else if (_subscribers.Count == 1)
        {
            if (_stopping.IsCompleted)
            {
                StartSource();
            }
            else
            {
                _ = RestartAfterStopAsync(_stopping);
            }
        }
        return subscription;
    }

    public void Publish(T value)
    {
        if (_disposed)
        {
            return;
        }

        _latest = value;
        _hasValue = true;
        Replay();
    }

    public void Replay()
    {
        if (!_hasValue)
        {
            return;
        }

        var value = _latest!;
        foreach (var subscriber in _subscribers.ToArray())
        {
            subscriber.Deliver(value);
        }
    }

    public void RequestRefresh()
    {
        if (_disposed || _subscribers.Count == 0 || _createSource is null)
        {
            return;
        }

        if (_source is null)
        {
            StartSource();
            return;
        }

        try
        {
            _source.RequestRefresh();
        }
        catch (Exception ex)
        {
            _reportError(ex);
        }
    }

    private async Task RestartAfterStopAsync(Task stop)
    {
        await stop.ConfigureAwait(false);
        if (!_disposed)
        {
            try
            {
                _post!(StartSource);
            }
            catch (Exception ex)
            {
                _reportError(ex);
            }
        }
    }

    private void StartSource()
    {
        if (_disposed || _subscribers.Count == 0 || _source is not null || !_stopping.IsCompleted)
        {
            return;
        }

        try
        {
            var source = _createSource!();
            _source = source;
            source.Start(value => _post!(() =>
            {
                // A callback can still be queued when the last subscriber leaves.
                if (ReferenceEquals(source, _source))
                {
                    Publish(value);
                }
            }));
        }
        catch (Exception ex)
        {
            StopSource();
            _reportError(ex);
        }
    }

    private void Unsubscribe(Subscription subscription)
    {
        if (_subscribers.Remove(subscription) && _subscribers.Count == 0 && _createSource is not null)
        {
            StopSource();
        }
    }

    private void StopSource()
    {
        _latest = default;
        _hasValue = false;
        if (_source is { } source)
        {
            _source = null;
            _stopping = StopAsync(source);
        }
    }

    private async Task StopAsync(IDataSource<T> source)
    {
        try
        {
            await source.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _reportError(ex);
        }
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        _subscribers.Clear();
        StopSource();
        return new ValueTask(_stopping);
    }

    private sealed class Subscription(DataFeed<T> feed, Action<T> onValue) : IDisposable
    {
        private bool _disposed;

        public void Deliver(T value)
        {
            if (!_disposed && !feed._disposed)
            {
                try
                {
                    onValue(value);
                }
                catch (Exception ex)
                {
                    feed._reportError(ex);
                }
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                feed.Unsubscribe(this);
            }
        }
    }
}
