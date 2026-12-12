using StellaTide.Domain;

namespace StellaTide.Application;

internal interface IAccountTokenSource : IAsyncDisposable
{
    Task<TokenActivitySummary?> ReadAsync(CancellationToken cancellationToken = default);
}
