using StellaTide.Domain;

namespace StellaTide.Application;

// A sign-out or a conflicting account invalidates an earlier account summary.
// An inaccessible executable or a transient RPC error does not establish sign-out.
internal sealed class TokenAccountInvalidatedException(string code) : Exception(code);

internal interface IAccountTokenSource : IAsyncDisposable
{
    // Return the history fingerprint even for an empty summary so the monitor
    // can invalidate older totals on an account switch between reads.
    string? AccountKey => null;

    Task<TokenActivitySummary?> ReadAsync(CancellationToken cancellationToken = default);
}
