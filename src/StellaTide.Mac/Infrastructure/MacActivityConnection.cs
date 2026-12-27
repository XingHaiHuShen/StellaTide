using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using StellaTide.Infrastructure.Codex;
using StellaTide.MacCheck;

namespace StellaTide.Mac.Infrastructure;

// Activity checks share a process while there is work. Quota and diagnostics
// keep their independent one-shot clients and never wait for this connection.
internal sealed class MacActivityConnection(
    Func<string?, CliLocation> locate,
    Func<string, string, ProcessStartInfo> start,
    TimeSpan? requestTimeout = null,
    TimeSpan? idleTimeout = null) : ICodexAppServerSession
{
    private readonly Lock _gate = new();
    private readonly TimeSpan _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(10);
    private readonly long _idleMilliseconds = (long)(idleTimeout ?? TimeSpan.FromMinutes(1)).TotalMilliseconds;
    private string? _selectedPath;
    private Client? _current;
    private Task _closing = Task.CompletedTask;
    private bool _disposed;

    internal MacActivityConnection() : this(CliLocator.Find, CodexProbe.StartInfo) { }

    // Ignore unsolicited methods and output. A failure exposes only its category.
    public event EventHandler<string>? NotificationReceived { add { } remove { } }
    public event EventHandler<string>? DiagnosticMessage { add { } remove { } }

    internal void SelectExecutable(string? absolutePath)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_selectedPath == absolutePath) return;
            _selectedPath = absolutePath;
            CloseClient();
        }
    }

    public Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken cancellationToken) =>
        ReadAsync(method, parameters, optional: false, cancellationToken);

    public Task<JsonElement> RequestOptionalAsync(string method, object? parameters, CancellationToken cancellationToken) =>
        ReadAsync(method, parameters, optional: true, cancellationToken);

    private async Task<JsonElement> ReadAsync(string method, object? parameters, bool optional,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (method is not ("thread/turns/list" or "thread/list" or "thread/read" or "hooks/list"))
            throw new InvalidOperationException("Activity.Unsupported");

        Client client;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_current is { Ready.IsCompleted: true } previous &&
                (!previous.Ready.IsCompletedSuccessfully || !previous.Rpc.IsRunning))
                CloseClient();

            var path = _selectedPath;
            client = _current ??= new Client(_closing, (rpc, token) => StartAsync(rpc, path, token), CloseIdle);
            client.Idle.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            client.Readers++;
        }

        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, client.Lifetime.Token);
        var reconnect = false;
        try
        {
            request.CancelAfter(_requestTimeout);
            await client.Ready.WaitAsync(request.Token).ConfigureAwait(false);
            request.Token.ThrowIfCancellationRequested();
            var reply = await client.Rpc.RequestAsync(method, parameters, request.Token).ConfigureAwait(false);
            request.Token.ThrowIfCancellationRequested();
            return reply;
        }
        catch (Exception error)
        {
            // Optional reads must not tear down other checks. If hooks/list is
            // the only check, a stuck client cannot rely on a regular poll to recover.
            reconnect = error is IOException || (request.IsCancellationRequested &&
                (!optional || method == "hooks/list" || !cancellationToken.IsCancellationRequested));
            cancellationToken.ThrowIfCancellationRequested();
            client.Lifetime.Token.ThrowIfCancellationRequested();
            if (request.IsCancellationRequested || error is OperationCanceledException)
                throw new TimeoutException("Activity.TimedOut");
            if (client.Ready.IsCompletedSuccessfully && method == "thread/turns/list" &&
                error is InvalidOperationException invalid && CodexThreadNotLoadedException.Identify(invalid) is { } id &&
                Guid.TryParseExact(id, "D", out _))
                throw new CodexThreadNotLoadedException(id);

            throw new InvalidOperationException($"Activity.{CodexCheck.Classify(error)}");
        }
        finally
        {
            lock (_gate)
            {
                // Coalesce startup trust checks without keeping a process alive
                // between minute polls. Preserve any longer lease from a session read.
                var idle = method == "hooks/list" ? Math.Min(3000, _idleMilliseconds) : _idleMilliseconds;
                client.IdleUntil = Math.Max(client.IdleUntil, Environment.TickCount64 + idle);
                if (--client.Readers == 0)
                {
                    if (_current != client) client.Drained.SetResult();
                    else if (reconnect || !client.Ready.IsCompletedSuccessfully) CloseClient();
                    else ScheduleIdle(client);
                }
                else if (_current == client && reconnect && !optional) CloseClient();
            }
        }
    }

    private async Task StartAsync(JsonRpcConnection rpc, string? path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var executable = locate(path).Executable ?? throw new InvalidOperationException("CLI unavailable.");
        var info = start(executable, "app-server");
        cancellationToken.ThrowIfCancellationRequested();
        rpc.Start(info);
        // Even a continuous stream of overlapping optional requests must
        // eventually abandon an unresponsive shared handshake.
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshake.CancelAfter(_requestTimeout);
        var hello = await rpc.RequestAsync("initialize", new
        {
            clientInfo = new { name = "stellatide", title = "StellaTide", version = Program.VersionNumber.ToString() },
            capabilities = new { experimentalApi = true, optOutNotificationMethods = Array.Empty<string>() }
        }, handshake.Token).ConfigureAwait(false);
        if (hello.ValueKind != JsonValueKind.Object) throw new JsonException();
        await rpc.NotifyAsync("initialized", new { }, handshake.Token).ConfigureAwait(false);
    }

    private void CloseIdle(Client client)
    {
        lock (_gate)
        {
            if (_current != client || client.Readers != 0) return;
            // A previous callback may already be queued when a new read starts.
            if (Environment.TickCount64 >= client.IdleUntil) CloseClient();
            else ScheduleIdle(client);
        }
    }

    private static void ScheduleIdle(Client client) =>
        client.Idle.Change(Math.Max(0, client.IdleUntil - Environment.TickCount64), Timeout.Infinite);

    private void CloseClient()
    {
        if (_current is not { } client) return;
        _current = null;
        if (client.Readers == 0) client.Drained.TrySetResult();
        _closing = client.DisposeAsync().AsTask();
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            CloseClient();
            return new ValueTask(_closing);
        }
    }

    private sealed class Client : IAsyncDisposable
    {
        internal readonly JsonRpcConnection Rpc = new();
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly TaskCompletionSource Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Timer Idle;
        internal readonly Task Ready;
        internal long IdleUntil;
        internal int Readers;

        internal Client(Task closing, Func<JsonRpcConnection, CancellationToken, Task> initialize, Action<Client> expire)
        {
            Idle = new Timer(_ => expire(this));
            // Discovery, process launch and teardown stay off the AppKit thread.
            Ready = Task.Run(async () =>
            {
                await closing.ConfigureAwait(false);
                await initialize(Rpc, Lifetime.Token).ConfigureAwait(false);
            });
        }

        public async ValueTask DisposeAsync()
        {
            Idle.Dispose();
            await Lifetime.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            await Drained.Task.ConfigureAwait(false);
            await Ready.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Lifetime.Dispose();
            try
            {
                // A launcher can exit leaving another process holding a pipe.
                await Rpc.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or Win32Exception or TimeoutException or InvalidOperationException)
            {
            }
        }
    }
}
