using StellaTide.Application;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Infrastructure.Codex;

public sealed class CodexRateLimitResetConsumer(
    ICodexAppServerSession session,
    RateLimitResetAttemptStore attemptStore) : IRateLimitResetConsumer
{
    public Task<RateLimitResetOutcome> ConsumeAsync(
        string? creditId,
        CancellationToken cancellationToken = default) =>
        ConsumeCoreAsync(creditId, default, cancellationToken);

    Task<RateLimitResetOutcome> IRateLimitResetConsumer.ConsumeAsync(
        string? creditId, ResetContext context, CancellationToken cancellationToken) =>
        ConsumeCoreAsync(creditId, context, cancellationToken);

    private async Task<RateLimitResetOutcome> ConsumeCoreAsync(
        string? creditId, ResetContext context, CancellationToken cancellationToken)
    {
        if (creditId is not null && string.IsNullOrWhiteSpace(creditId))
        {
            throw new ArgumentException("Credit ID cannot be empty.", nameof(creditId));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var idempotencyKey = attemptStore.GetOrCreate(creditId, context);
        var parameters = new Dictionary<string, object?>
        {
            ["idempotencyKey"] = idempotencyKey
        };
        if (creditId is not null)
        {
            parameters["creditId"] = creditId;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var result = await session.RequestAsync(
                "account/rateLimitResetCredit/consume",
                parameters,
                cancellationToken)
            .ConfigureAwait(false);

        var outcome = result.GetProperty("outcome").GetString() switch
        {
            "reset" => RateLimitResetOutcome.Reset,
            "alreadyRedeemed" => RateLimitResetOutcome.AlreadyRedeemed,
            "nothingToReset" => RateLimitResetOutcome.NothingToReset,
            "noCredit" => RateLimitResetOutcome.NoCredit,
            var unknownOutcome => throw new InvalidOperationException(
                $"Unknown rate-limit reset outcome: {unknownOutcome ?? "<null>"}.")
        };
        attemptStore.Complete(creditId);
        return outcome;
    }
}
