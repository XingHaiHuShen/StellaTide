using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex.Hooks;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Infrastructure;

// A hook sends a single, bounded metadata frame and closes. Missed lifecycle
// events are recovered separately from trusted logs. Approval waits are live only.
internal sealed class MacActivitySignals(string directory) : ICodexActivitySignalSource
{
    private const string SocketName = "a.sock";
    private const int FrameLimit = 1024;
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private static readonly JsonSerializerOptions FrameOptions = new()
    {
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _listener;
    private bool _disposed;

    public event Action<CodexActivitySignal>? SignalReceived;

    internal static void EnsurePrivateDirectory(string directory) => CheckDirectory(directory, create: true);

    private static void CheckDirectory(string directory, bool create)
    {
        // Darwin's sockaddr_un.sun_path allows 104 bytes including the terminator.
        if (Encoding.UTF8.GetByteCount(Path.Combine(directory, SocketName)) > 103)
            throw new PathTooLongException("Invalid activity socket path.");
        MacActivityDirectory.CheckPath(directory);
        if (OperatingSystem.IsWindows())
        {
            // The Mac project also runs its synthetic socket tests on Windows.
            if (create) Directory.CreateDirectory(directory);
            return;
        }

        if (create) Directory.CreateDirectory(directory, Private);
        if (File.GetUnixFileMode(directory) != Private ||
            OperatingSystem.IsMacOS() && DarwinFile.LStat(directory).Uid != DarwinFile.CurrentUid)
            throw new IOException("Expected a private activity directory.");
    }

    private static ulong SocketInode(string path)
    {
        var entry = DarwinFile.LStat(path);
        if ((entry.Mode & 0xf000) != 0xc000 || entry.Links != 1 || entry.Uid != DarwinFile.CurrentUid)
            throw new IOException("Unexpected activity socket.");
        return entry.Inode;
    }

    [DllImport("libc", EntryPoint = "getpeereid", ExactSpelling = true)]
    private static extern int GetPeerId(SafeSocketHandle handle, out uint uid, out uint gid);

    private static bool SameUser(Socket socket) => !OperatingSystem.IsMacOS() ||
        GetPeerId(socket.SafeHandle, out var uid, out _) == 0 && uid == DarwinFile.CurrentUid;

    private static Socket NewSocket() => new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is not null) return Task.CompletedTask;
            EnsurePrivateDirectory(directory);
            var path = Path.Combine(directory, SocketName);
            var endpoint = new UnixDomainSocketEndPoint(path);
            var socket = NewSocket();
            Mutex? lease = null;
            try
            {
                // Keep the named handle alive until the socket has unlinked its
                // path. No thread owns the mutex across asynchronous operations.
                var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
                lease = new Mutex(false, $"StellaTide.Activity.{key}",
                    new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false }, out bool created);
                if (!created) throw new IOException("Another activity listener is running.");
                if (OperatingSystem.IsMacOS() && Path.Exists(path)) ReclaimAbandonedSocket(path, endpoint);
                socket.Bind(endpoint);
                socket.Listen(128);
                _listener = ListenAsync(socket, lease, _lifetime.Token);
            }
            catch
            {
                socket.Dispose();
                lease?.Dispose();
                throw;
            }
        }
        return Task.CompletedTask;
    }

    private static void ReclaimAbandonedSocket(string path, UnixDomainSocketEndPoint endpoint)
    {
        var inode = SocketInode(path);
        using var probe = NewSocket();
        probe.Blocking = false;
        try
        {
            probe.Connect(endpoint);
            throw new IOException("Another activity listener is running.");
        }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused)
        {
            // A killed process leaves an unconnected socket node.
            if (SocketInode(path) != inode) throw new IOException("Activity socket changed.");
            File.Delete(path);
        }
    }

    private async Task ListenAsync(Socket server, Mutex lease, CancellationToken token)
    {
        using (lease)
        using (server)
        {
            var frame = new byte[FrameLimit + 1];
            while (!token.IsCancellationRequested)
            {
                Socket client;
                try
                {
                    // The backlog accepts parallel short-lived writers. Consume
                    // complete frames in connection order, even after disconnect.
                    client = await server.AcceptAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (SocketException)
                {
                    await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }

                using var connection = client;
                try
                {
                    if (!SameUser(connection)) continue;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromMilliseconds(250));
                    using var stream = new NetworkStream(connection);
                    int count = await stream.ReadAtLeastAsync(frame, frame.Length, throwOnEndOfStream: false,
                        deadline.Token).ConfigureAwait(false);
                    if (count is 0 or > FrameLimit) continue;
                    var signal = JsonSerializer.Deserialize<CodexActivitySignal>(frame.AsSpan(0, count), FrameOptions);
                    if (signal is not null && Valid(signal) && !token.IsCancellationRequested)
                        SignalReceived?.Invoke(signal);
                }
                catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or JsonException)
                {
                    // One interrupted or malformed hook cannot end monitoring.
                }
            }
        }
    }

    private static bool Valid(CodexActivitySignal signal) =>
        !signal.Recovered && signal.TimestampTicks > 0 && signal.TimestampTicks <= DateTime.UtcNow.AddSeconds(1).Ticks &&
        Identifier(signal.SessionId) && signal.Kind switch
        {
            CodexActivitySignalKind.TurnStarted or CodexActivitySignalKind.TurnStopped or
                CodexActivitySignalKind.PermissionRequested => Identifier(signal.TurnId),
            CodexActivitySignalKind.SessionEnded => signal.TurnId is null,
            _ => false
        };

    private static bool Identifier(string? value) => value is { Length: > 0 and <= 256 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static async Task<int> RunHookAsync(string directory, bool permission, Stream input, Stream output)
    {
        try
        {
            // Console streams can block inside an async read. Bound the entire
            // single-use process even when the underlying stream ignores cancellation.
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(permission ? 250 : 1000));
            var token = timeout.Token;
            await Task.Run(() => ReportAsync(directory, permission, input, output, token), token)
                .WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Timeouts and broken stdio have no effect on the Codex decision.
        }
        return 0;
    }

    internal static async Task ReportAsync(string directory, bool permission, Stream input, Stream output, CancellationToken token)
    {
        try
        {
            await SendAsync(directory, permission, input, token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The hook is advisory, including when the menu bar app is closed.
        }
        // An approval hook must produce no decision or output, even for bad input.
        if (!permission)
        {
            await output.WriteAsync("{\"continue\":true}\n"u8.ToArray(), token).ConfigureAwait(false);
            await output.FlushAsync(token).ConfigureAwait(false);
        }
    }

    private static async Task SendAsync(string directory, bool permission, Stream input, CancellationToken token)
    {
        long ticks = DateTime.UtcNow.Ticks;
        var signal = await CodexActivityHookPayloadParser.ParseAsync(input, token).ConfigureAwait(false);
        if (signal is null || (signal.Kind == CodexActivitySignalKind.PermissionRequested) != permission) return;
        signal = signal with { TimestampTicks = ticks };
        if (!Valid(signal)) return;
        CheckDirectory(directory, create: false);
        var path = Path.Combine(directory, SocketName);
        if (OperatingSystem.IsMacOS()) _ = SocketInode(path);
        using var socket = NewSocket();
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token).ConfigureAwait(false);
        if (!SameUser(socket)) return;
        using var stream = new NetworkStream(socket);
        var frame = JsonSerializer.SerializeToUtf8Bytes(new
        {
            signal.Kind, signal.SessionId, signal.TurnId, signal.TimestampTicks
        });
        await stream.WriteAsync(frame, token).ConfigureAwait(false);
        socket.Shutdown(SocketShutdown.Send);
    }

    public void AcknowledgeCompletion(CodexActivitySignal start)
    {
        // No start records are persisted by this source.
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
            if (_listener is not null) await _listener.ConfigureAwait(false);
        }
        finally
        {
            _lifetime.Dispose();
        }
    }
}
