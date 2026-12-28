using System.Collections.Concurrent;
using StellaTide.Application.Plugins;

namespace StellaTide.Tests;

public sealed class DataFeedTests
{
    [Fact]
    public async Task ExternalFeedKeepsLatestReadingWhileNobodyIsListening()
    {
        var errors = new List<Exception>();
        await using var feed = new DataFeed<Temperature>(new Temperature(18), errors.Add);
        var first = new List<Temperature>();
        var second = new List<Temperature>();
        using (feed.Subscribe(first.Add))
        {
            feed.Publish(new Temperature(19));
        }

        feed.Publish(new Temperature(20));
        using var subscription = feed.Subscribe(second.Add);

        Assert.Equal([new Temperature(18), new Temperature(19)], first);
        Assert.Equal([new Temperature(20)], second);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task SubscribersShareOneLazySourceAndReceiveTheLatestReading()
    {
        using var posts = new BlockingCollection<Action>();
        var errors = new ConcurrentQueue<Exception>();
        var sources = new List<Sensor>();
        await using var feed = new DataFeed<Temperature>(() =>
        {
            var source = new Sensor();
            sources.Add(source);
            return source;
        }, posts.Add, errors.Enqueue);

        feed.RequestRefresh();
        Assert.Empty(sources);
        var first = new List<Temperature>();
        var second = new List<Temperature>();
        var firstSubscription = feed.Subscribe(first.Add);
        var sensor = Assert.Single(sources);
        sensor.Send(20);
        Assert.Empty(first);
        DispatchUntil(posts, () => first.Count != 0);

        var secondSubscription = feed.Subscribe(second.Add);
        Assert.Equal([new Temperature(20)], second);
        feed.RequestRefresh();
        Assert.Single(sources);
        Assert.Equal(1, sensor.RefreshCount);
        firstSubscription.Dispose();
        Assert.Equal(0, sensor.DisposeCount);
        sensor.Send(21);
        DispatchUntil(posts, () => second.Count == 2);
        secondSubscription.Dispose();

        Assert.Equal([new Temperature(20)], first);
        Assert.Equal([new Temperature(20), new Temperature(21)], second);
        Assert.Equal(1, sensor.DisposeCount);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task ReopeningWaitsForOldSourceAndDropsQueuedAndLateUpdates()
    {
        using var posts = new BlockingCollection<Action>();
        var errors = new ConcurrentQueue<Exception>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new Sensor(release.Task);
        var next = new Sensor();
        var created = 0;
        await using var feed = new DataFeed<Temperature>(
            () => ++created == 1 ? old : next, posts.Add, errors.Enqueue);
        var readings = new List<Temperature>();
        IDisposable reopened;
        try
        {
            using (feed.Subscribe(readings.Add))
            {
                old.Send(11);
                DispatchUntil(posts, () => readings.Count != 0);
                readings.Clear();
                old.Send(12);
            }

            Assert.Equal(1, old.DisposeCount);
            reopened = feed.Subscribe(readings.Add);
            feed.RequestRefresh();
            old.Send(13);
            while (posts.TryTake(out var post))
            {
                post();
            }

            Assert.Empty(readings);
            Assert.Equal(1, created);
        }
        finally
        {
            release.TrySetResult();
        }

        DispatchUntil(posts, () => next.Started);
        old.Send(14);
        next.Send(25);
        DispatchUntil(posts, () => readings.Contains(new Temperature(25)));
        reopened.Dispose();
        Assert.Equal([new Temperature(25)], readings);
        Assert.Equal(2, created);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task ChangingCollectionScopeClearsTheOldReadingAndDrainsBeforeReusingTheReader()
    {
        using var posts = new BlockingCollection<Action>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new Sensor(release.Task);
        var next = new Sensor();
        int created = 0;
        var errors = new List<Exception>();
        await using var feed = new DataFeed<Temperature>(
            () => ++created == 1 ? old : next, posts.Add, errors.Add);
        var first = new List<Temperature>();
        var second = new List<Temperature>();
        feed.Restart(new(0));
        Assert.Equal(0, created);
        using var subscription = feed.Subscribe(first.Add);
        try
        {
            old.Send(12);
            DispatchUntil(posts, () => first.Count > 0);
            old.Send(13);
            feed.Restart(new(0));
            Assert.Equal([new Temperature(12), new Temperature(0)], first);
            using var secondSubscription = feed.Subscribe(second.Add);
            feed.Restart(new(-1));
            Assert.Equal([new Temperature(0), new Temperature(-1)], second);
            Assert.Equal(1, old.DisposeCount);
            Assert.Equal(1, created);
        }
        finally { release.TrySetResult(); }
        DispatchUntil(posts, () => next.Started);
        old.Send(14);
        next.Send(21);
        DispatchUntil(posts, () => first.Count == 4);
        Assert.Equal([new Temperature(12), new Temperature(0), new Temperature(-1), new Temperature(21)], first);
        Assert.Equal(2, created);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task FailedStartReleasesTheSourceAndRefreshCanRetry()
    {
        var posts = new Queue<Action>();
        var errors = new List<Exception>();
        var broken = new Sensor(startError: new InvalidOperationException("offline"));
        var replacement = new Sensor();
        var created = 0;
        await using var feed = new DataFeed<Temperature>(
            () => ++created == 1 ? broken : replacement, posts.Enqueue, errors.Add);
        var readings = new List<Temperature>();
        using var subscription = feed.Subscribe(readings.Add);
        Assert.Equal(1, broken.DisposeCount);
        Assert.Equal("offline", Assert.Single(errors).Message);
        feed.RequestRefresh();
        broken.Send(19);
        replacement.Send(20);
        while (posts.TryDequeue(out var post))
        {
            post();
        }
        Assert.Equal([new Temperature(20)], readings);
        Assert.Equal(2, created);
    }

    [Fact]
    public async Task DisposingDuringReopenWaitsForShutdownAndNeverStartsAnotherSource()
    {
        var posts = new ConcurrentQueue<Action>();
        var errors = new ConcurrentQueue<Exception>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sensor = new Sensor(release.Task);
        var created = 0;
        var feed = new DataFeed<Temperature>(() =>
        {
            created++;
            return sensor;
        }, posts.Enqueue, errors.Enqueue);
        var readings = new List<Temperature>();
        var subscription = feed.Subscribe(readings.Add);
        sensor.Send(33);
        subscription.Dispose();
        using var reopened = feed.Subscribe(readings.Add);
        var stopping = feed.DisposeAsync().AsTask();
        Assert.False(stopping.IsCompleted);
        release.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        while (posts.TryDequeue(out var post))
        {
            post();
        }
        Assert.Equal(1, created);
        Assert.Equal(1, sensor.DisposeCount);
        Assert.Empty(errors);
        Assert.Empty(readings);
        Assert.Throws<ObjectDisposedException>(() => feed.Subscribe(readings.Add));
    }

    [Fact]
    public async Task CreationFailureIsReportedAndShutdownStillCompletes()
    {
        using var posts = new BlockingCollection<Action>();
        var errors = new ConcurrentQueue<Exception>();
        var error = new InvalidOperationException("sensor unavailable");
        var feed = new DataFeed<Temperature>(() => throw error, posts.Add, errors.Enqueue);
        using var subscription = feed.Subscribe(_ => { });

        await feed.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(error, Assert.Single(errors));
    }

    [Fact]
    public async Task RefreshAndDisposalFailuresAreReportedWithoutFaultingShutdown()
    {
        using var posts = new BlockingCollection<Action>();
        var errors = new ConcurrentQueue<Exception>();
        var refreshError = new InvalidOperationException("sensor read failed");
        var disposeError = new InvalidOperationException("sensor shutdown failed");
        var sensor = new Sensor(Task.FromException(disposeError), refreshError);
        var feed = new DataFeed<Temperature>(() => sensor, posts.Add, errors.Enqueue);
        using var subscription = feed.Subscribe(_ => { });

        feed.RequestRefresh();
        await feed.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Collection(errors,
            error => Assert.Same(refreshError, error),
            error => Assert.Same(disposeError, error));
        Assert.Equal(1, sensor.DisposeCount);
    }

    // Pump on the subscribing thread, including continuations posted after asynchronous teardown.
    private static void DispatchUntil(BlockingCollection<Action> posts, Func<bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!done())
        {
            posts.Take(timeout.Token)();
        }
    }

    private sealed record Temperature(int Celsius);

    private sealed class Sensor(Task? shutdown = null, Exception? refreshError = null, Exception? startError = null)
        : IDataSource<Temperature>
    {
        private Action<Temperature>? _publish;

        public bool Started => _publish is not null;
        public int RefreshCount { get; private set; }
        public int DisposeCount { get; private set; }

        public void Start(Action<Temperature> publish)
        {
            _publish = publish;
            if (startError is not null)
            {
                throw startError;
            }
        }

        public void Send(int celsius) => _publish!(new Temperature(celsius));

        public void RequestRefresh()
        {
            RefreshCount++;
            if (refreshError is not null)
            {
                throw refreshError;
            }
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return new ValueTask(shutdown ?? Task.CompletedTask);
        }
    }
}
