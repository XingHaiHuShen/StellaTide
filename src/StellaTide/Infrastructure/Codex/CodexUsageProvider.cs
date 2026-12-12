using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Codex;

public sealed class CodexUsageProvider : IUsageProvider
{
    private readonly ICodexAppServerSession _session;
    private readonly CodexReadSession _reads;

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
        var result = await _reads.ReadAsync("account/rateLimits/read", cancellationToken)
            .ConfigureAwait(false);
        var rateLimits = CodexRateLimitsParser.Parse(result);

        return new UsageSnapshot(rateLimits, DateTimeOffset.Now);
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
        _session.NotificationReceived -= SessionOnNotificationReceived;
        _session.DiagnosticMessage -= SessionOnDiagnosticMessage;
        return _reads.DisposeAsync();
    }
}
