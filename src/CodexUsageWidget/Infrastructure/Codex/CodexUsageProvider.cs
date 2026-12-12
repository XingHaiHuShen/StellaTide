using System.Text.Json;
using CodexUsageWidget.Application;
using CodexUsageWidget.Domain;

namespace CodexUsageWidget.Infrastructure.Codex;

public sealed class CodexUsageProvider : IUsageProvider
{
    private readonly ICodexAppServerSession _session;
    private readonly ICodexAppServerSession _tokenSession;
    private readonly Lock _lifetimeLock = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<Task> _activeRequests = [];
    private Task? _disposeTask;
    private bool _disposed;

    public CodexUsageProvider(ICodexAppServerSession session, ICodexAppServerSession? tokenSession = null)
    {
        _session = session;
        _tokenSession = tokenSession ?? session;
        _session.NotificationReceived += SessionOnNotificationReceived;
        _session.DiagnosticMessage += SessionOnDiagnosticMessage;
    }

    public event EventHandler? RateLimitsChanged;
    public event EventHandler<string>? DiagnosticMessage;

    public async Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync(_session, "account/rateLimits/read", cancellationToken)
            .ConfigureAwait(false);
        var rateLimits = CodexRateLimitsParser.Parse(result);

        return new UsageSnapshot(rateLimits, TokenActivity: null, DateTimeOffset.Now);
    }

    public async Task<TokenActivitySummary?> ReadTokenActivityAsync(CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync(_tokenSession, "account/usage/read", cancellationToken)
            .ConfigureAwait(false);
        return CodexTokenUsageParser.Parse(result);
    }

    private async Task<JsonElement> RequestAsync(
        ICodexAppServerSession session,
        string method,
        CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource linkedCancellation;
        lock (_lifetimeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            _activeRequests.Add(completion.Task);
        }

        try
        {
            return await session.RequestAsync(method, parameters: null, linkedCancellation.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            linkedCancellation.Dispose();
            lock (_lifetimeLock)
            {
                _activeRequests.Remove(completion.Task);
                completion.SetResult();
            }
        }
    }

    private void SessionOnNotificationReceived(object? sender, string method)
    {
        if (method == "account/rateLimits/updated")
        {
            RateLimitsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void SessionOnDiagnosticMessage(object? sender, string message) =>
        DiagnosticMessage?.Invoke(this, message);

    public ValueTask DisposeAsync()
    {
        lock (_lifetimeLock)
        {
            if (_disposeTask is null)
            {
                _disposed = true;
                _disposeTask = DisposeCoreAsync(_activeRequests.ToArray());
            }

            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync(Task[] activeRequests)
    {
        _session.NotificationReceived -= SessionOnNotificationReceived;
        _session.DiagnosticMessage -= SessionOnDiagnosticMessage;

        using (_lifetime)
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(activeRequests).ConfigureAwait(false);

            try
            {
                await _session.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (!ReferenceEquals(_tokenSession, _session))
                {
                    await _tokenSession.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }
}
