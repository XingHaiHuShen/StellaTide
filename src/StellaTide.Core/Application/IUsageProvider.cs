using StellaTide.Domain;

namespace StellaTide.Application;

// A definitive sign-out invalidates confirmations immediately. A failed
// network read alone cannot establish that the user changed accounts.
internal sealed class UsageSignInRequiredException(string code) : InvalidOperationException(code);

// The quota may be unusable even when its owner is identifiable. Keep the
// fingerprint in memory only, separate from the report and error message.
internal sealed class UsageQuotaUnavailableException(string code, string observedAccount) : InvalidOperationException(code)
{
    internal string ObservedAccount { get; } = observedAccount;
}

// Unlike a quota notification, an account change immediately invalidates
// account-bound work, even if reading the new limits subsequently fails.
internal sealed class UsageAccountChangedEventArgs : EventArgs
{
    // A short-lived quota probe can obtain the replacement reading on its
    // own connection. Do not start another process for its handshake.
    internal bool RefreshInProgress { get; init; }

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
