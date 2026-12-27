using System.Text.Json;
using StellaTide.Application;
using StellaTide.Diagnostics;

namespace StellaTide.Infrastructure.Codex;

// Each source owns a separate session. Drain its reads before closing the transport,
// including the app-server reconnection cleanup that follows a cancelled request.
internal sealed class CodexReadSession(ICodexAppServerSession session) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _activeReads;
    private Task? _disposeTask;
    private bool _disposed;

    public async Task<JsonElement> ReadAsync(string method, CancellationToken cancellationToken,
        Action<JsonRpcConnection>? bindReset = null)
    {
        CancellationTokenSource linked;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            _activeReads++;
        }

        try
        {
            if (bindReset != null && session is CodexAppServerSession server)
            {
                var (result, connection) = await server.ReadForResetAsync(method, linked.Token).ConfigureAwait(false);
                bindReset(connection);
                return result;
            }
            return await session.RequestAsync(method, parameters: null, linked.Token).ConfigureAwait(false);
        }
        catch (InvalidOperationException error) when (CodexCheck.Classify(error) == CheckResult.SignIn)
        {
            // Either connection may be the first to observe an expired login,
            // even when Codex has sent no account/updated notification.
            if (method == "account/usage/read") throw new TokenAccountInvalidatedException("TokenActivity.SignIn");
            throw new UsageSignInRequiredException("SignIn");
        }
        finally
        {
            linked.Dispose();
            lock (_gate)
            {
                if (--_activeReads == 0 && _disposed)
                {
                    _drained.SetResult();
                }
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is null)
            {
                _disposed = true;
                if (_activeReads == 0)
                {
                    _drained.SetResult();
                }

                _disposeTask = DisposeCoreAsync();
            }

            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            await _drained.Task.ConfigureAwait(false);
            _lifetime.Dispose();
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }
}
