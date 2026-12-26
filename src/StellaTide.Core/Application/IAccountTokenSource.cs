using StellaTide.Domain;

namespace StellaTide.Application;

// A sign-out or a conflicting account invalidates an earlier account summary.
// An inaccessible executable or a transient RPC error does not establish sign-out.
internal sealed class TokenAccountInvalidatedException(string code) : Exception(code);

internal interface IAccountTokenSource : IAsyncDisposable
{
    Task<TokenActivitySummary?> ReadAsync(CancellationToken cancellationToken = default);
}
