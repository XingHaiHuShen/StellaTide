using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Infrastructure.Codex;

public sealed class CodexRateLimitResetConsumer(
    ICodexAppServerSession session,
    RateLimitResetAttemptStore attemptStore) : IRateLimitResetConsumer
{
    IReadOnlyList<ResetWindow> IRateLimitResetConsumer.RestoreWindows() => attemptStore.RestoreWindows();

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
        var idempotencyKey = attemptStore.GetOrCreate(creditId, context, out var created);
        var parameters = new Dictionary<string, object?>
        {
            ["idempotencyKey"] = idempotencyKey
        };
        if (creditId is not null)
        {
            parameters["creditId"] = creditId;
        }

        const string method = "account/rateLimitResetCredit/consume";
        var sending = false;
        void BeforeSend()
        {
            context.BeforeSend?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            sending = true;
        }

        JsonElement result;
        try
        {
            if (context.BeforeSend is not null)
            {
                result = await session.RequestGuardedAsync(method, parameters, BeforeSend, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                BeforeSend();
                result = await session.RequestAsync(method, parameters, cancellationToken).ConfigureAwait(false);
            }
        }
        catch when (created && !sending)
        {
            // Only a new key that never reached the writer is safe to discard.
            attemptStore.Complete(creditId);
            throw;
        }

        var outcome = result.GetProperty("outcome").GetString() switch
        {
            "reset" => RateLimitResetOutcome.Reset,
            "alreadyRedeemed" => RateLimitResetOutcome.AlreadyRedeemed,
            "nothingToReset" => RateLimitResetOutcome.NothingToReset,
            "noCredit" => RateLimitResetOutcome.NoCredit,
            var unknownOutcome => throw new InvalidOperationException(
                $"Unknown rate-limit reset outcome: {unknownOutcome ?? "<null>"}.")
        };
        attemptStore.Complete(creditId, context, outcome);
        return outcome;
    }
}
