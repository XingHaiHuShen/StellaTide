using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Codex;

internal sealed class CodexAccountTokenSource(ICodexAppServerSession session) : IAccountTokenSource
{
    private readonly CodexReadSession _reads = new(session);

    public async Task<TokenActivitySummary?> ReadAsync(CancellationToken cancellationToken = default)
    {
        var result = await _reads.ReadAsync("account/usage/read", cancellationToken).ConfigureAwait(false);
        return CodexTokenUsageParser.Parse(result);
    }

    public ValueTask DisposeAsync() => _reads.DisposeAsync();
}
