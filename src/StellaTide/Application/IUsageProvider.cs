using StellaTide.Domain;

namespace StellaTide.Application;

// Unlike a quota notification, an account change immediately invalidates
// account-bound work, even if reading the new limits subsequently fails.
internal sealed class UsageAccountChangedEventArgs : EventArgs
{
    // Each notification has its own acknowledgement. A standalone provider
    // still owns retries when no monitor schedules a replacement read.
    internal volatile bool RefreshQueued;
}

public interface IUsageProvider : IAsyncDisposable
{
    event EventHandler? RateLimitsChanged;

    event EventHandler<string>? DiagnosticMessage;

    Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken = default);
}
