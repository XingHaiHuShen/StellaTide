using System.Buffers.Binary;
using System.IO;
using System.IO.Enumeration;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;
using StellaTide.Application;
using StellaTide.Infrastructure.Windows;

namespace StellaTide.Infrastructure.Codex.Hooks;

public sealed class CodexActivityPipeSignalSource : ICodexActivitySignalSource
{
    private const int MaximumPayloadBytes = 4096;
    private const int MaximumIdentifierLength = 256;
    private const int DefaultReadTimeoutMilliseconds = 1000;
    private static readonly JsonSerializerOptions SignalJson = new() { RespectRequiredConstructorParameters = true };

    private readonly string _pipeName;
    private readonly TimeSpan _readTimeout;
    private readonly string? _stateDirectory;
    private readonly object _signalLock = new();
    private readonly Dictionary<string, SessionSignalOrder> _signalOrder = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StateRead> _stateVersions = new(StringComparer.Ordinal);
    private Task? _recoveryTask;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Channel<NamedPipeServerStream> _acceptedClients =
        Channel.CreateUnbounded<NamedPipeServerStream>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
    private Task? _listenTask;
    private Task? _processTask;
    private int _disposed;

    public CodexActivityPipeSignalSource(
        string pipeName = CodexActivityPipeClient.DefaultPipeName,
        int readTimeoutMilliseconds = DefaultReadTimeoutMilliseconds,
        string? stateDirectory = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(readTimeoutMilliseconds);
        _pipeName = pipeName;
        _readTimeout = TimeSpan.FromMilliseconds(readTimeoutMilliseconds);
        _stateDirectory = stateDirectory ?? (pipeName == CodexActivityPipeClient.DefaultPipeName
            ? Path.Combine(AppPaths.LocalDataDirectory, "activity-state")
            : null);
    }

    public event Action<CodexActivitySignal>? SignalReceived;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (_listenTask is null)
        {
            // Open the first instance before starting any worker. A busy or
            // inaccessible pipe must fail this enable request, not the next exit.
            var first = CreateServer();
            _processTask = ProcessClientsAsync(_lifetime.Token);
            _listenTask = ListenAsync(first, _lifetime.Token);
        }
        if (_stateDirectory is not null)
        {
            _recoveryTask ??= RecoverStateAsync(_lifetime.Token);
        }
        return Task.CompletedTask;
    }

    public void AcknowledgeCompletion(CodexActivitySignal start)
    {
        // Use the bridge's filename rules and mutex to avoid overwriting a concurrent hook.
        if (_stateDirectory is null || start.Kind != CodexActivitySignalKind.TurnStarted ||
            !IsValid(start) || start.TimestampTicks <= 0 || start.SessionId.Length > 128 ||
            start.SessionId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
        {
            return;
        }

        try
        {
            using var mutex = new Mutex(false, @"Local\StellaTide.ActivityState." + start.SessionId);
            try
            {
                if (!mutex.WaitOne(200))
                {
                    return;
                }
            }
            catch (AbandonedMutexException)
            {
                // This thread now owns the mutex. Validate the file before replacing it.
            }

            try
            {
                var file = new FileInfo(Path.Combine(_stateDirectory, start.SessionId + ".json"));
                if (File.GetAttributes(_stateDirectory).HasFlag(FileAttributes.ReparsePoint) || !IsStateFile(file))
                {
                    return;
                }

                var saved = JsonSerializer.Deserialize<CodexActivitySignal>(File.ReadAllText(file.FullName), SignalJson);
                if (saved == start with { Recovered = false })
                {
                    WriteCompletedState(file.FullName, start);
                }
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or WaitHandleCannotBeOpenedException)
        {
            // Recovery is best effort. A later launch can recheck the original start.
        }
    }

    private static bool IsStateFile(FileInfo file) =>
        file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
        file.Length is > 0 and <= MaximumPayloadBytes;

    private static void WriteCompletedState(string path, CodexActivitySignal start)
    {
        // Preserve the original timestamp so a new signal always wins, even if already in flight.
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        var stream = File.Open(temporaryPath, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (stream)
            {
                JsonSerializer.Serialize(stream, new
                {
                    Kind = CodexActivitySignalKind.TurnStopped,
                    start.SessionId,
                    start.TurnId,
                    start.TimestampTicks
                });
            }

            File.Replace(temporaryPath, path, null);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private async Task ListenAsync(NamedPipeServerStream? pipe, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    pipe ??= CreateServer();
                    await WaitForClientAsync(pipe, cancellationToken).ConfigureAwait(false);
                    if (!_acceptedClients.Writer.TryWrite(pipe)) break;
                    pipe = null; // The ordered reader owns this instance now.
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // An accepted client can temporarily occupy the last pipe
                    // instance. Let the reader drain it before listening again.
                    pipe?.Dispose();
                    pipe = null;
                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            pipe?.Dispose();
            _acceptedClients.Writer.TryComplete();
        }
    }

    internal static async Task WaitForClientAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        try
        {
            await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x800700E8))
        {
            // Windows ERROR_NO_DATA: a short-lived client already connected and
            // closed between CreateNamedPipe and ConnectNamedPipe. Its buffered
            // frame still belongs in the ordered queue, even with IsConnected false.
        }
    }

    internal static async Task<CodexActivitySignal?> ReadClientAsync(
        NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        if (pipe.IsConnected)
        {
            return await ReadSignalAsync(pipe, cancellationToken).ConfigureAwait(false);
        }
        // No more bytes can arrive. Inspect the one frame without rebinding the
        // asynchronous handle or waiting for a client that already disconnected.
        using var buffered = PipeBuffer.Snapshot(pipe.SafePipeHandle, sizeof(int) + MaximumPayloadBytes);
        return await ReadSignalAsync(buffered, cancellationToken).ConfigureAwait(false);
    }

    private NamedPipeServerStream CreateServer() => new(
        _pipeName,
        PipeDirection.In,
        NamedPipeServerStream.MaxAllowedServerInstances,
        PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
        MaximumPayloadBytes,
        MaximumPayloadBytes);

    private async Task ProcessClientsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var pipe in _acceptedClients.Reader
                               .ReadAllAsync(cancellationToken)
                               .ConfigureAwait(false))
            {
                using (pipe)
                {
                    using var readTimeout =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    readTimeout.CancelAfter(_readTimeout);
                    try
                    {
                        var signal = await ReadClientAsync(pipe, readTimeout.Token)
                            .ConfigureAwait(false);
                        if (signal is not null)
                        {
                            DispatchSignal(signal);
                        }
                    }
                    catch (OperationCanceledException) when (readTimeout.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // One disconnected hook must not terminate delivery for all future hooks.
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void DispatchSignal(CodexActivitySignal signal)
    {
        lock (_signalLock)
        {
            if (signal.TimestampTicks > 0)
            {
                if (!_signalOrder.TryGetValue(signal.SessionId, out var order))
                {
                    order = new SessionSignalOrder();
                    _signalOrder.Add(signal.SessionId, order);
                }

                if (!order.Accept(signal))
                {
                    return;
                }
            }
            SignalReceived?.Invoke(signal);
        }
    }

    private sealed class SessionSignalOrder
    {
        // A late Stop for A may arrive before the earlier Start or Stop for B. Only
        // starts and session ends supersede all older events across the session.
        private const int MaximumPendingStops = 8;
        private readonly Dictionary<string, long> _stops = new(StringComparer.Ordinal);
        private long _sessionTicks;

        public bool Accept(CodexActivitySignal signal)
        {
            var ticks = signal.TimestampTicks;
            if (ticks <= _sessionTicks ||
                (signal.Kind != CodexActivitySignalKind.SessionEnded &&
                 _stops.TryGetValue(signal.TurnId!, out var stoppedAt) && ticks <= stoppedAt))
            {
                return false;
            }

            // A permission prompt belongs to a turn, and must not suppress
            // its original Start/Stop when two deliveries cross.
            if (signal.Kind == CodexActivitySignalKind.PermissionRequested)
            {
                return true;
            }
            if (signal.Kind == CodexActivitySignalKind.TurnStopped)
            {
                _stops[signal.TurnId!] = ticks;
                if (_stops.Count <= MaximumPendingStops)
                {
                    return true;
                }

                // Bound stop-only streams without letting an evicted turn restart.
                ticks = _stops.Values.Min();
            }

            _sessionTicks = ticks;
            foreach (var (turnId, timestamp) in _stops)
            {
                if (timestamp <= ticks)
                {
                    _stops.Remove(turnId);
                }
            }
            return true;
        }
    }

    private readonly record struct StateVersion(DateTime WrittenUtc, long Length);
    private readonly record struct StateRead(StateVersion Version, int RetryDelay = 0, long RetryAt = long.MaxValue);

    private FileSystemEnumerable<FileInfo> ChangedStateFiles(
        string directory, long nowMilliseconds, CancellationToken cancellationToken)
    {
        // This single directory is polled twice per second. Materialize only changed files.
        var versions = _stateVersions.GetAlternateLookup<ReadOnlySpan<char>>();
        return new(directory, static (ref FileSystemEntry entry) => (FileInfo)entry.ToFileSystemInfo(),
            new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return !entry.IsDirectory && entry.Length is > 0 and <= MaximumPayloadBytes &&
                    entry.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                    (!versions.TryGetValue(entry.FileName, out var previous) ||
                     previous.Version != new StateVersion(entry.LastWriteTimeUtc.UtcDateTime, entry.Length) ||
                     nowMilliseconds >= previous.RetryAt);
            }
        };
    }

    private async Task RecoverStateAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            do
            {
                await PollStateFilesAsync(Environment.TickCount64, cancellationToken).ConfigureAwait(false);
            } while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    internal async Task PollStateFilesAsync(long nowMilliseconds, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!Directory.Exists(_stateDirectory) ||
                File.GetAttributes(_stateDirectory).HasFlag(FileAttributes.ReparsePoint))
                return;

            foreach (var file in ChangedStateFiles(_stateDirectory, nowMilliseconds, cancellationToken))
            {
                var version = new StateVersion(file.LastWriteTimeUtc, file.Length);
                CodexActivitySignal? signal;
                try
                {
                    // Allow the hook to atomically replace this snapshot during a read.
                    using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                        FileShare.Read | FileShare.Delete, MaximumPayloadBytes, useAsync: true);
                    if (stream.Length != version.Length) continue;
                    using var reader = new StreamReader(stream);
                    var json = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                    signal = JsonSerializer.Deserialize<CodexActivitySignal>(json, SignalJson);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A busy file can become readable again with no change in metadata.
                    continue;
                }
                catch (JsonException)
                {
                    signal = null;
                }

                if (IsValid(signal) && signal!.Kind != CodexActivitySignalKind.PermissionRequested &&
                    signal.TimestampTicks > 0 &&
                    string.Equals(file.Name, signal.SessionId + ".json", StringComparison.OrdinalIgnoreCase))
                {
                    DispatchSignal(signal with { Recovered = true });
                    _stateVersions[file.Name] = new(version);
                    continue;
                }

                // Back off only the same invalid version. A new write is eligible on the next tick.
                var delay = _stateVersions.TryGetValue(file.Name, out var previous) && previous.Version == version
                    ? Math.Min(30_000, previous.RetryDelay * 2)
                    : 1_000;
                _stateVersions[file.Name] = new(version, delay, nowMilliseconds + delay);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task<CodexActivitySignal?> ReadSignalAsync(
        Stream input,
        CancellationToken cancellationToken)
    {
        var lengthPrefix = new byte[sizeof(int)];
        try
        {
            await input.ReadExactlyAsync(lengthPrefix, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException)
        {
            return null;
        }

        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(lengthPrefix);
        if (payloadLength <= 0 || payloadLength > MaximumPayloadBytes)
        {
            return null;
        }

        var payload = new byte[payloadLength];
        try
        {
            await input.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
            var signal = JsonSerializer.Deserialize<CodexActivitySignal>(payload, SignalJson);
            return IsValid(signal) ? signal : null;
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or JsonException)
        {
            return null;
        }
    }

    private static bool IsValid(CodexActivitySignal? signal) =>
        signal is not null &&
        signal.TimestampTicks >= 0 && signal.TimestampTicks <= DateTime.MaxValue.Ticks &&
        signal.Kind is CodexActivitySignalKind.TurnStarted or CodexActivitySignalKind.TurnStopped
            or CodexActivitySignalKind.SessionEnded or CodexActivitySignalKind.PermissionRequested &&
        !string.IsNullOrWhiteSpace(signal.SessionId) &&
        signal.SessionId.Length <= MaximumIdentifierLength &&
        (signal.Kind == CodexActivitySignalKind.SessionEnded ||
         (!string.IsNullOrWhiteSpace(signal.TurnId) &&
          signal.TurnId.Length <= MaximumIdentifierLength));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_listenTask ?? Task.CompletedTask, _processTask ?? Task.CompletedTask,
                _recoveryTask ?? Task.CompletedTask).ConfigureAwait(false);
        }
        finally
        {
            // Cancellation can stop the consumer just before the listener
            // queues its last client. Drain only after both tasks have exited.
            while (_acceptedClients.Reader.TryRead(out var pipe)) pipe.Dispose();
            _lifetime.Dispose();
        }
    }
}
