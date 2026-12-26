using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Infrastructure.Codex;

public sealed class CodexRateLimitResetConsumer(
    ICodexAppServerSession session,
    RateLimitResetAttemptStore attemptStore) : IRateLimitResetConsumer
{
    IReadOnlyList<ResetWindow> IRateLimitResetConsumer.RestoreWindows(UsageRateLimits? reading) =>
        attemptStore.RestoreWindows(reading);

    bool IRateLimitResetConsumer.TrySaveResetGuards(string? account, IReadOnlyList<RateLimitResetCredit>? credits) =>
        attemptStore.Journal.TrySaveResetGuards(account, credits);

    public Task<RateLimitResetOutcome> ConsumeAsync(
        string? creditId, CancellationToken cancellationToken = default) =>
        ResetCreditRequest.SendAsync(attemptStore.Journal, session.RequestGuardedAsync, creditId, default, cancellationToken);

    Task<RateLimitResetOutcome> IRateLimitResetConsumer.ConsumeAsync(
        string? creditId, ResetContext context, CancellationToken cancellationToken)
    {
        if (session is not CodexAppServerSession server)
            return ResetCreditRequest.SendAsync(attemptStore.Journal, session.RequestGuardedAsync, creditId, context, cancellationToken);
        if (context.Session is not CodexUsageProvider.ResetSession preflight || context.BeforeSend is null)
            throw new ResetAccountChangedException();
        var connection = preflight.TakeConnection();
        return ResetCreditRequest.SendAsync(attemptStore.Journal,
            (method, parameters, beforeSend, token) =>
                server.RequestGuardedAsync(connection, method, parameters, beforeSend, token),
            creditId, context, cancellationToken);
    }
}
