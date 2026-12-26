using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Codex;

internal sealed class CodexAccountTokenSource(ICodexAppServerSession session) : IAccountTokenSource
{
    private readonly CodexReadSession _reads = new(session);

    public string? AccountKey { get; private set; }

    public async Task<TokenActivitySummary?> ReadAsync(CancellationToken cancellationToken = default)
    {
        var result = await _reads.ReadAsync("account/usage/read", cancellationToken).ConfigureAwait(false);
        AccountKey = CodexRateLimitsParser.ReadAccountKey(result);
        return CodexTokenUsageParser.Parse(result);
    }

    public ValueTask DisposeAsync() => _reads.DisposeAsync();
}
