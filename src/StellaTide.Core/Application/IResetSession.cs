using StellaTide.Domain;

namespace StellaTide.Application;

// A provider that normally closes its connection after every read can keep
// just the preflight connection alive until this particular operation ends.
internal interface IResetSessionProvider
{
    IResetSession CreateResetSession();
}

internal interface IResetSession : IAsyncDisposable
{
    Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken);
}
