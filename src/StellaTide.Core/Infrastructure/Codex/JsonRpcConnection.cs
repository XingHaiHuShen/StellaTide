using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace StellaTide.Infrastructure.Codex;

internal sealed class JsonRpcConnection : IAsyncDisposable
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private Process? _process;
    private StreamWriter? _stdin;
    private Task? _readTask;
    private Task? _diagnosticTask;
    private bool _reportedInvalidOutput;
    private long _nextRequestId;

    public event EventHandler<string>? NotificationReceived;

    public event EventHandler<string>? DiagnosticMessage;

    public event EventHandler? Closed;

    public bool IsRunning => _process is { HasExited: false } && _readTask is { IsCompleted: false };

    public void Start(ProcessStartInfo startInfo)
    {
        if (_process is not null)
        {
            throw new InvalidOperationException("This JSON-RPC connection has already been started.");
        }

        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };
        process.Exited += ProcessOnExited;

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Unable to start codex app-server.");
            }
        }
        catch
        {
            process.Exited -= ProcessOnExited;
            process.Dispose();
            throw;
        }

        _process = process;
        _stdin = process.StandardInput;
        _stdin.AutoFlush = true;
        _readTask = ReadLoopAsync(process.StandardOutput, _lifetime.Token);
        _diagnosticTask = ReadDiagnosticsAsync(process.StandardError, _lifetime.Token);
    }

    public async Task<JsonElement> RequestAsync(
        string method,
        object? parameters,
        CancellationToken cancellationToken,
        Action? beforeSend = null)
    {
        var id = Interlocked.Increment(ref _nextRequestId);
        var completion = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, completion))
        {
            throw new InvalidOperationException("Could not track the Codex request.");
        }

        try
        {
            var payload = parameters is null
                ? new { method, id }
                : (object)new { method, id, @params = parameters };
            await WriteMessageAsync(payload, cancellationToken, beforeSend).ConfigureAwait(false);

            using var registration = cancellationToken.Register(
                () => completion.TrySetCanceled(cancellationToken));
            return await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public Task NotifyAsync(string method, object parameters, CancellationToken cancellationToken) =>
        WriteMessageAsync(new { method, @params = parameters }, cancellationToken);

    private async Task WriteMessageAsync(object payload, CancellationToken cancellationToken, Action? beforeSend = null)
    {
        var writer = _stdin ?? throw new InvalidOperationException("Codex app-server is not running.");
        var json = JsonSerializer.Serialize(payload);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            beforeSend?.Invoke();
            await writer.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    FailPending(new IOException("Codex app-server output closed."));
                    break;
                }

                HandleIncomingLine(line);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DiagnosticMessage?.Invoke(this, $"Codex app-server stdout processing failed ({ex.GetType().Name}).");
            FailPending(ex);
        }
    }

    private void HandleIncomingLine(string line)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            ReportInvalidOutput();
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                ReportInvalidOutput();
                return;
            }
            // A server request may use the same ID as one of our pending reads.
            // Only notifications carry a method without an ID.
            if (root.TryGetProperty("method", out var method))
            {
                if (method.TextOrNull() is not { } name) ReportInvalidOutput();
                else if (!root.TryGetProperty("id", out _) &&
                    (name != "account/updated" || !IsInitialRoutingReady(root)))
                    NotificationReceived?.Invoke(this, name);
                return;
            }
            CompletePendingRequest(root);
        }
    }

    // Codex announces the initial workspace route on each new connection.
    // That connection already reads fresh limits. Only an unambiguous
    // same-owner signal may skip invalidating an open confirmation.
    private static bool IsInitialRoutingReady(JsonElement root)
    {
        if (!root.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("reason", out var reason) || reason.TextOrNull() != "workspaceRoutingReady")
            return false;
        return root.EnumerateObject().Count(p => p.NameEquals("params")) == 1 &&
            parameters.EnumerateObject().Count(p => p.NameEquals("reason")) == 1;
    }

    private void ReportInvalidOutput()
    {
        // Neither stream is safe to log verbatim. Report noise once per connection.
        if (_reportedInvalidOutput) return;
        _reportedInvalidOutput = true;
        DiagnosticMessage?.Invoke(this, "Ignored invalid JSON on Codex app-server stdout.");
    }

    private void CompletePendingRequest(JsonElement root)
    {
        if (!root.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number ||
            !idElement.TryGetInt64(out var id))
        {
            ReportInvalidOutput();
            return;
        }
        if (!_pending.TryGetValue(id, out var completion)) return;

        if (root.TryGetProperty("error", out var error))
        {
            completion.TrySetException(new InvalidOperationException(FormatRpcError(error)));
        }
        else if (root.TryGetProperty("result", out var result))
        {
            completion.TrySetResult(result.Clone());
        }
        else
        {
            completion.TrySetException(new InvalidOperationException("Invalid Codex reply."));
        }
    }

    private async Task ReadDiagnosticsAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        // Drain even unterminated stderr in bounded chunks so the child can continue writing.
        var buffer = new char[1024];
        var reported = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (count == 0)
                {
                    break;
                }

                if (!reported && !buffer.AsSpan(0, count).IsWhiteSpace())
                {
                    reported = true;
                    DiagnosticMessage?.Invoke(this, "Codex app-server wrote to stderr.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void ProcessOnExited(object? sender, EventArgs e)
    {
        var exitCode = _process?.ExitCode;
        var message = exitCode == 0
            ? "Codex app-server stopped."
            : $"Codex app-server exited with code {exitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}.";
        DiagnosticMessage?.Invoke(this, message);
        FailPending(new InvalidOperationException(message));
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private static string FormatRpcError(JsonElement error)
    {
        if (error.ValueKind != JsonValueKind.Object ||
            !error.TryGetProperty("message", out var message) || message.TextOrNull() is not { } detail)
        {
            return "Invalid Codex reply.";
        }
        var code = error.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetRawText() : "unknown";
        return $"Codex app-server error {code}: {detail}";
    }

    private void FailPending(Exception exception)
    {
        foreach (var completion in _pending.Values)
        {
            completion.TrySetException(exception);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        FailPending(new OperationCanceledException("Codex usage client is shutting down."));

        if (_stdin is not null)
        {
            try
            {
                await _stdin.DisposeAsync().ConfigureAwait(false);
            }
            catch (IOException)
            {
            }
        }

        if (_process is { HasExited: false } process)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
            }
        }

        await AwaitBackgroundTaskAsync(_readTask).ConfigureAwait(false);
        await AwaitBackgroundTaskAsync(_diagnosticTask).ConfigureAwait(false);

        if (_process is not null)
        {
            _process.Exited -= ProcessOnExited;
            _process.Dispose();
        }

        _writeLock.Dispose();
        _lifetime.Dispose();
    }

    private static async Task AwaitBackgroundTaskAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
    }
}
