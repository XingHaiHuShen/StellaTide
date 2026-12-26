using StellaTide.Application;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Infrastructure.Codex;

public sealed class CodexRateLimitResetConsumer(
    ICodexAppServerSession session,
    RateLimitResetAttemptStore attemptStore) : IRateLimitResetConsumer
{
    IReadOnlyList<ResetWindow> IRateLimitResetConsumer.RestoreWindows() => attemptStore.RestoreWindows();

    public Task<RateLimitResetOutcome> ConsumeAsync(
        string? creditId, CancellationToken cancellationToken = default) =>
        ResetCreditRequest.SendAsync(attemptStore.Journal, session.RequestGuardedAsync, creditId, default, cancellationToken);

    Task<RateLimitResetOutcome> IRateLimitResetConsumer.ConsumeAsync(
        string? creditId, ResetContext context, CancellationToken cancellationToken) =>
        ResetCreditRequest.SendAsync(attemptStore.Journal, session.RequestGuardedAsync, creditId, context, cancellationToken);
}
