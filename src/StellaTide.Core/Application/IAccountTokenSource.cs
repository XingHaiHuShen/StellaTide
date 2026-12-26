using StellaTide.Domain;

namespace StellaTide.Application;

// A sign-out or a conflicting account invalidates an earlier account summary.
// An inaccessible executable or a transient RPC error does not establish sign-out.
internal sealed class TokenAccountInvalidatedException(string code) : Exception(code);

internal interface IAccountTokenSource : IAsyncDisposable
{
    // The monitor creates a fresh source for each read. A source that checks
    // identity itself (Mac) need not expose the reply's fingerprint.
    string? AccountKey => null;

    Task<TokenActivitySummary?> ReadAsync(CancellationToken cancellationToken = default);
}
