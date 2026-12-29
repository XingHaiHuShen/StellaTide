using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace StellaTide.Infrastructure.Codex;

public sealed class CodexAppServerSession : ICodexAppServerSession
{
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly Func<(ProcessStartInfo StartInfo, string? Fallback)> _resolve;
    private Task<(ProcessStartInfo StartInfo, string? Fallback)>? _lookup;
    private volatile JsonRpcConnection? _connection;
    private volatile bool _disposed;

    public CodexAppServerSession() : this(CodexProcessStartInfoFactory.Resolve) { }

    internal CodexAppServerSession(Func<(ProcessStartInfo StartInfo, string? Fallback)> resolve) =>
        _resolve = resolve;

    public event EventHandler<string>? NotificationReceived;

    public event EventHandler<string>? DiagnosticMessage;

    public async Task<JsonElement> RequestOptionalAsync(
        string method,
        object? parameters,
        CancellationToken cancellationToken)
    {
        var connection = await GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        // The transport removes only this request ID on cancellation. Leave recovery
        // of a stalled connection to the regular activity and read-state checks.
        return await connection.RequestAsync(method, parameters, cancellationToken).ConfigureAwait(false);
    }

    public async Task<JsonElement> RequestAsync(
        string method,
        object? parameters,
        CancellationToken cancellationToken)
    {
        var connection = await GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await RequestCoreAsync(connection, method, parameters, null, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<(JsonElement Result, JsonRpcConnection Connection)> ReadForResetAsync(
        string method, CancellationToken cancellationToken)
    {
        var connection = await GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var result = await RequestCoreAsync(connection, method, null, null, cancellationToken).ConfigureAwait(false);
        return (result, connection);
    }

    // A normal refresh can reconnect while the reset key is being saved. Its
    // new CLI may already be serving another account before quota has arrived.
    internal Task<JsonElement> RequestGuardedAsync(JsonRpcConnection connection,
        string method, object parameters, Action beforeSend, CancellationToken cancellationToken)
    {
        void Verify()
        {
            if (!ReferenceEquals(_connection, connection) || !connection.IsRunning)
                throw new Application.ResetAccountChangedException();
        }
        Verify();
        return RequestCoreAsync(connection, method, parameters, () =>
        {
            Verify();
            beforeSend();
        }, cancellationToken);
    }

    // The live transport must never fall back to an unbound send.
    Task<JsonElement> ICodexAppServerSession.RequestGuardedAsync(
        string method, object parameters, Action beforeSend, CancellationToken cancellationToken) =>
        throw new Application.ResetAccountChangedException();

    private async Task<JsonElement> RequestCoreAsync(JsonRpcConnection connection, string method,
        object? parameters, Action? beforeSend, CancellationToken cancellationToken)
    {
        try
        {
            return await connection.RequestAsync(method, parameters, cancellationToken, beforeSend).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A process can remain alive while its protocol loop is stuck. Reconnect on the next request.
            await _startLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (ReferenceEquals(_connection, connection))
                {
                    await DisposeConnectionAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _startLock.Release();
            }
            throw;
        }
    }

    private async Task<JsonRpcConnection> GetConnectionAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_connection is { IsRunning: true } activeConnection)
        {
            return activeConnection;
        }

        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connection is { IsRunning: true } connectionStartedByAnotherRequest)
            {
                return connectionStartedByAnotherRequest;
            }

            await DisposeConnectionAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            // A PATH lookup can block on a share. Keep at most one read-only
            // lookup in flight even if its original caller has timed out.
            if (_lookup is not { IsCompleted: false })
            {
                _lookup = Task.Run(_resolve, CancellationToken.None);
                _ = ObserveLookupFailureAsync(_lookup);
            }
            // Only the waiting request may launch. Keep Process.Start off the
            // dispatcher even when the lookup completes before this await.
            var (startInfo, fallback) = await _lookup.WaitAsync(cancellationToken)
                .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            ObjectDisposedException.ThrowIf(_disposed, this);
            _connection = await StartConnectionAsync(startInfo, fallback, cancellationToken).ConfigureAwait(false);
            return _connection;
        }
        finally
        {
            if (_lookup is { IsCompleted: true }) _lookup = null;
            _startLock.Release();
        }
    }

    // The last waiter can cancel before the OS reports a lookup error.
    private static async Task ObserveLookupFailureAsync(Task lookup) =>
        await lookup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    internal Task<JsonRpcConnection> StartConnectionAsync(
        ProcessStartInfo startInfo, string? fallback, CancellationToken cancellationToken) =>
        StartConnectionAsync(startInfo, fallback, diagnostic: false, cancellationToken);

    internal async Task<JsonRpcConnection> StartConnectionAsync(
        ProcessStartInfo startInfo, string? fallback, bool diagnostic, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connection = new JsonRpcConnection();
        connection.NotificationReceived += ConnectionOnNotificationReceived;
        connection.DiagnosticMessage += ConnectionOnDiagnosticMessage;
        try
        {
            connection.Start(startInfo);
            using var startupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startupTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            await InitializeAsync(connection, diagnostic, startupTimeout.Token).ConfigureAwait(false);
            return connection;
        }
        catch (Exception ex)
        {
            Unsubscribe(connection);
            if (diagnostic)
            {
                await DisposeDiagnosticConnectionAsync(connection).ConfigureAwait(false);
            }
            else
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            // An npm update can replace the native binary between discovery and startup.
            // Only retry the handshake, never a usage request or a reset operation.
            if (fallback is null || cancellationToken.IsCancellationRequested ||
                ex is not (Win32Exception or IOException or InvalidOperationException or OperationCanceledException))
            {
                throw;
            }

            DiagnosticMessage?.Invoke(this, "Native Codex startup failed. Retrying with the npm launcher.");
            return await StartConnectionAsync(CodexProcessStartInfoFactory.Create(fallback), null, diagnostic, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    internal static async Task DisposeDiagnosticConnectionAsync(JsonRpcConnection connection)
    {
        // A third-party launcher can leave a child holding a pipe even when
        // initialize fails. Keep the diagnostic bounded and preserve its result.
        try
        {
            await connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or Win32Exception or TimeoutException or InvalidOperationException)
        {
        }
    }

    private static async Task InitializeAsync(
        JsonRpcConnection connection,
        bool diagnostic,
        CancellationToken cancellationToken)
    {
        var hello = await connection.RequestAsync(
                "initialize",
                new
                {
                    clientInfo = new
                    {
                        name = diagnostic ? "stellatide_diagnostic" : "stellatide",
                        title = diagnostic ? "StellaTide Diagnostics" : "StellaTide",
                        version = typeof(CodexAppServerSession).Assembly
                            .GetName()
                            .Version?
                            .ToString(3) ?? "unknown"
                    },
                    capabilities = new
                    {
                        experimentalApi = true,
                        optOutNotificationMethods = Array.Empty<string>()
                    }
                },
                cancellationToken)
            .ConfigureAwait(false);

        if (diagnostic && hello.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Invalid Codex initialization result.");
        }
        await connection.NotifyAsync("initialized", new { }, cancellationToken).ConfigureAwait(false);
    }

    private void ConnectionOnNotificationReceived(object? sender, string method) =>
        NotificationReceived?.Invoke(this, method);

    private void ConnectionOnDiagnosticMessage(object? sender, string message) =>
        DiagnosticMessage?.Invoke(this, message);

    private async Task DisposeConnectionAsync()
    {
        if (_connection is null)
        {
            return;
        }

        var connection = _connection;
        _connection = null;
        Unsubscribe(connection);
        await connection.DisposeAsync().ConfigureAwait(false);
    }

    private void Unsubscribe(JsonRpcConnection connection)
    {
        connection.NotificationReceived -= ConnectionOnNotificationReceived;
        connection.DiagnosticMessage -= ConnectionOnDiagnosticMessage;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _startLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisposeConnectionAsync().ConfigureAwait(false);
        }
        finally
        {
            _startLock.Release();
            _startLock.Dispose();
        }
    }
}
