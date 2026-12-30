using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Codex;

public sealed class CodexUsageProvider : IUsageProvider, IResetSessionProvider
{
    private readonly ICodexAppServerSession _session;
    private readonly CodexReadSession _reads;
    private volatile UsageAccountChangedEventArgs? _accountRevision;

    public CodexUsageProvider(ICodexAppServerSession session)
    {
        _session = session;
        _reads = new CodexReadSession(session);
        _session.NotificationReceived += SessionOnNotificationReceived;
        _session.DiagnosticMessage += SessionOnDiagnosticMessage;
    }

    public event EventHandler? RateLimitsChanged;
    public event EventHandler<string>? DiagnosticMessage;

    IResetSession IResetSessionProvider.CreateResetSession() => new ResetSession(this);

    // Borrow the exact quota connection for one operation. The provider
    // remains responsible for disposing the long-lived Windows transport.
    internal sealed class ResetSession(CodexUsageProvider provider) : IResetSession
    {
        private JsonRpcConnection? _connection;

        public bool CanRetryRead => true;

        public async Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken)
        {
            _connection = null;
            JsonRpcConnection? verified = null;
            var snapshot = await provider.ReadUsageAsync(connection => verified = connection, cancellationToken)
                .ConfigureAwait(false);
            _connection = ResetCreditSelection.HasGeneralWindow(snapshot.ResetLimits, snapshot.FetchedAt) ? verified : null;
            return snapshot;
        }

        internal JsonRpcConnection TakeConnection() =>
            Interlocked.Exchange(ref _connection, null) ?? throw new ResetAccountChangedException();

        public ValueTask DisposeAsync()
        {
            _connection = null;
            return ValueTask.CompletedTask;
        }
    }

    public Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default) =>
        ReadUsageAsync(null, cancellationToken);

    private async Task<UsageSnapshot> ReadUsageAsync(Action<JsonRpcConnection>? bindReset,
        CancellationToken cancellationToken)
    {
        // A concurrent account change can arrive while UsageMonitor's read gate
        // is held. Discard that response before it can authorize a reset.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var revision = _accountRevision;
            var result = await _reads.ReadAsync("account/rateLimits/read", cancellationToken, bindReset)
                .ConfigureAwait(false);
            var rateLimits = CodexRateLimitsParser.Parse(result);
            var current = _accountRevision;
            if (ReferenceEquals(revision, current))
            {
                var fetchedAt = DateTimeOffset.Now;
                return new UsageSnapshot(rateLimits, fetchedAt)
                {
                    ResetSource = ResetCreditSelection.For(rateLimits, rateLimits.Limits, fetchedAt)
                };
            }
            if (current?.RefreshQueued == true)
            {
                break;
            }
        }
        throw new InvalidOperationException("The account changed during the quota read.");
    }

    private void SessionOnNotificationReceived(object? sender, string method)
    {
        if (method == "account/updated")
        {
            var change = new UsageAccountChangedEventArgs();
            _accountRevision = change;
            RateLimitsChanged?.Invoke(this, change);
        }
        else if (method == "account/rateLimits/updated")
        {
            RateLimitsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void SessionOnDiagnosticMessage(object? sender, string message) =>
        DiagnosticMessage?.Invoke(this, message);

    public ValueTask DisposeAsync()
    {
        _session.NotificationReceived -= SessionOnNotificationReceived;
        _session.DiagnosticMessage -= SessionOnDiagnosticMessage;
        return _reads.DisposeAsync();
    }
}
