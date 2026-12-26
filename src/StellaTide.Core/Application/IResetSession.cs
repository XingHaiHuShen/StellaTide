using StellaTide.Domain;

namespace StellaTide.Application;

// The reset must go through the connection that returned its fresh quota.
// A host can borrow a long-lived connection or open a short-lived one.
internal interface IResetSessionProvider
{
    IResetSession CreateResetSession();
}

internal interface IResetSession : IAsyncDisposable
{
    // Only a host that can bind a new successful read may retry the
    // preflight. This never authorizes replaying a write.
    bool CanRetryRead => false;
    Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken);
}
