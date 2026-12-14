using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Codex;

public sealed class CodexUsageProvider : IUsageProvider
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

    public async Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default)
    {
        // A concurrent account change can arrive while UsageMonitor's read gate
        // is held. Discard that response before it can authorize a reset.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var revision = _accountRevision;
            var result = await _reads.ReadAsync("account/rateLimits/read", cancellationToken)
                .ConfigureAwait(false);
            var rateLimits = CodexRateLimitsParser.Parse(result);
            var current = _accountRevision;
            if (ReferenceEquals(revision, current))
            {
                return new UsageSnapshot(rateLimits, DateTimeOffset.Now);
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
