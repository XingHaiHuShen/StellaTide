using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Infrastructure.Codex;

internal static class ResetCreditRequest
{
    internal static async Task<RateLimitResetOutcome> SendAsync(ResetAttemptJournal attemptStore,
        Func<string, object, Action, CancellationToken, Task<JsonElement>> send,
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
            if (context.SelectedCredit is { } selected && !attemptStore.IsAvailableNow(selected))
                throw new ResetCreditUnavailableException();
            sending = true;
        }

        RateLimitResetOutcome outcome;
        try
        {
            var result = await send(method, parameters, BeforeSend, cancellationToken).ConfigureAwait(false);
            outcome = result.GetProperty("outcome").GetString() switch
            {
                "reset" => RateLimitResetOutcome.Reset,
                "alreadyRedeemed" => RateLimitResetOutcome.AlreadyRedeemed,
                "nothingToReset" => RateLimitResetOutcome.NothingToReset,
                "noCredit" => RateLimitResetOutcome.NoCredit,
                _ => throw new InvalidOperationException("Unrecognized rate-limit reset outcome.")
            };
        }
        catch when (created && !sending)
        {
            // Only a new key that never reached the writer is safe to discard.
            attemptStore.Complete(creditId, context, RateLimitResetOutcome.NoCredit);
            throw;
        }
        catch when (sending)
        {
            attemptStore.DeferRetry(idempotencyKey, context);
            throw;
        }

        attemptStore.Complete(creditId, context, outcome);
        return outcome;
    }
}
