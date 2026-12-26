using System.Security;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Mac.Infrastructure;

internal sealed class MacResetConsumer(ResetAttemptJournal journal) : IRateLimitResetConsumer
{
    // Scheduling and AppKit rendering only inspect the last check. The journal
    // independently revalidates the file and the operation before every write.
    internal sealed record Check(string? Account, PendingReset? Pending, bool Failed, IReadOnlySet<string>? Redeemed = null);
    private volatile Check _check = new(null, null, false);
    internal event Action<string>? StorageFailed;
    internal bool StorageError => _check.Failed;

    internal Check? For(string? account)
    {
        var check = _check;
        return check.Account == account ? check : null;
    }

    internal void Reload(string? account)
    {
        try
        {
            _check = account is null ? new(null, null, false)
                : new(account, journal.GetPending(account, out var redeemed), false, redeemed);
        }
        catch (Exception ex) when (StorageFailure(ex) && account is not null)
        {
            Fail(account);
        }
    }

    private static bool StorageFailure(Exception ex) => ex is IOException or InvalidDataException or
        UnauthorizedAccessException or SecurityException or ObjectDisposedException;

    private void Fail(string account)
    {
        _check = new(account, null, true);
        StorageFailed?.Invoke(account);
    }

    bool IRateLimitResetConsumer.CanSchedule(string account, string creditId, DateTimeOffset expiry)
    {
        if (For(account) is not { Failed: false } check || check.Redeemed?.Contains(creditId) == true) return false;
        if (check.Pending is not { } pending) return true;
        if (pending.CreditId == creditId) return pending.AutomaticExpiry == expiry && pending.RetryAt.HasValue;
        // A two-minute quota refresh can miss the entire next window. Arm
        // that timer now if the old card will be gone before the window opens.
        return pending.Expiry <= expiry - ResetContext.LeadTime;
    }

    IReadOnlyList<ResetWindow> IRateLimitResetConsumer.RestoreWindows(UsageRateLimits? reading) =>
        journal.RestoreWindows(reading);

    bool IRateLimitResetConsumer.TrySaveResetGuards(string? account, IReadOnlyList<RateLimitResetCredit>? credits) =>
        journal.TrySaveResetGuards(account, credits);

    Task<RateLimitResetOutcome> IRateLimitResetConsumer.ConsumeAsync(string? creditId, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Reset requires an active preflight.");

    async Task<RateLimitResetOutcome> IRateLimitResetConsumer.ConsumeAsync(
        string? creditId, ResetContext context, CancellationToken cancellationToken)
    {
        if (context.Session is not MacResetSession session || context.BeforeSend is null || context.AccountKey is null)
            throw new ResetAccountChangedException();
        try
        {
            return await ResetCreditRequest.SendAsync(journal, session.RequestGuardedAsync, creditId, context,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (StorageFailure(ex))
        {
            Fail(context.AccountKey);
            throw;
        }
    }
}
