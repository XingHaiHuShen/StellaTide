using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Settings;
using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac;

// Keep action bindings out of strings, accessibility labels and native tags.
internal sealed record ManualResetChoice
{
    internal required UsageSnapshot Source { get; init; }
    internal required object Generation { get; init; }
    internal RateLimitResetCredit? Credit { get; init; }
    internal int Number { get; init; }
    internal bool RetryPending { get; init; }
}

internal sealed record MacResetState(AutoResetState? Automatic = null, bool Ready = false,
    bool Busy = false, bool StorageError = false, bool Pending = false)
{
    internal UsageSnapshot? Source { get; init; }
    internal object? Generation { get; init; }
    internal PendingReset? Original { get; init; }
    internal IReadOnlySet<string>? Redeemed { get; init; }
    internal RateLimitResetUseStatus? ManualResult { get; init; }
    internal bool CanRetry => Pending && Original is not null && Ready && !StorageError &&
        Source?.ResetSource?.ResetCredits is { AvailableCount: > 0 } credits &&
        ResetCreditSelection.HasGeneralWindow(Source.ResetSource, Source.FetchedAt) &&
        (Original.CreditId is null || credits.Credits?.Any(card =>
            card.Id == Original.CreditId && card.ExpiresAt == Original.Expiry) == true);

    internal ManualResetChoice? Choice(RateLimitResetCredit? card, int number)
    {
        if (!Ready || Busy || StorageError || Source is null || Generation is null ||
            card is not null && Redeemed?.Contains(card.Id) == true ||
            Pending && (!CanRetry || Original?.CreditId != card?.Id)) return null;
        return new() { Source = Source, Generation = Generation, Credit = card, Number = number, RetryPending = Pending };
    }
}

// One lifetime per exclusive lease, independent of the optional home module.
internal sealed class MacResetController : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly UsageMonitor _monitor;
    private readonly MacResetFiles _files;
    private readonly MacResetConsumer _consumer;
    private readonly RateLimitResetUseCase _reset;
    private readonly AutoResetService _automatic;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Action _changed;
    private readonly TimeProvider _clock;
    private volatile UsageSnapshot? _latest;
    private sealed record Feedback(object Generation, RateLimitResetUseStatus Status);
    private volatile Feedback? _result;
    private volatile TaskCompletionSource? _manual;
    private Task? _shutdown;
    private int _released;

    internal MacResetController(UsageMonitor monitor, MacResetFiles files, Action changed, TimeProvider? clock = null)
    {
        _monitor = monitor;
        _files = files;
        _clock = clock ?? TimeProvider.System;
        _changed = changed;
        _consumer = new(new ResetAttemptJournal(files.ReadAttempts, files.WriteAttempts, _clock));
        _reset = new(_consumer, monitor);
        _automatic = new(monitor, _reset, new MacAutoResetPreferences(files), _clock);
        _consumer.StorageFailed += _automatic.Revoke;
        _automatic.Changed += AutoChanged;
        _reset.AvailabilityChanged += AvailabilityChanged;
        _monitor.AccountChanged += Invalidate;
        _monitor.RefreshFailed += Failed;
        _monitor.SnapshotUpdated += Published;
    }

    private void Invalidate()
    {
        _latest = null;
        _result = null;
    }

    private void Failed(UsageRefreshError _) => _latest = null;

    private void Published(UsageSnapshot snapshot)
    {
        _result = null;
        _consumer.Reload(snapshot.ResetLimits.AccountKey);
        _latest = snapshot;
        Recheck();
        _changed();
    }

    private void AutoChanged(AutoResetState _) => _changed();

    private void AvailabilityChanged()
    {
        if (!_reset.IsBusy && !_lifetime.IsCancellationRequested)
        {
            if (!_consumer.StorageError) _consumer.Reload(_monitor.AccountKey);
            Recheck();
        }
        _changed();
    }

    internal void Recheck() => _automatic.Recheck();

    internal bool TryDisableSource(Func<bool> save) => _reset.TryDisableSource(save);

    internal MacResetState State(UsageSnapshot? shown, bool fresh)
    {
        var account = _monitor.AccountKey;
        var generation = _monitor.AccountGeneration;
        var check = _consumer.For(account);
        bool ready = fresh && check is not null && shown?.ResetSource?.AccountKey is { } key && key == account &&
            ReferenceEquals(_latest, shown) && !_lifetime.IsCancellationRequested;
        return new(_automatic.Current, ready, _reset.IsBusy || _manual != null, check?.Failed == true, check?.Pending != null)
        {
            Source = ready ? shown : null,
            Generation = generation,
            Original = check?.Pending,
            Redeemed = check?.Redeemed,
            ManualResult = _result is { } last && ReferenceEquals(last.Generation, generation) ? last.Status : null
        };
    }

    internal bool SetAutomatic(bool enabled, AutoResetState observed)
    {
        if (enabled && (_latest?.ResetSource?.AccountKey is not { } account ||
            _consumer.For(account) is not { Failed: false } || _reset.IsBusy))
            return false;
        return !_lifetime.IsCancellationRequested && _automatic.TrySetEnabled(enabled, observed);
    }

    internal async Task<RateLimitResetUseStatus?> UseAsync(
        ManualResetChoice choice, Func<CancellationToken, Task<bool>> confirm)
    {
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_shutdown is not null || _manual is not null || _reset.IsBusy) return null;
            _manual = completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try
        {
            var account = choice.Source.ResetSource?.AccountKey;
            var card = choice.Credit;
            if (account is null || !ReferenceEquals(choice.Source, _latest) ||
                !ReferenceEquals(choice.Generation, _monitor.AccountGeneration) ||
                _consumer.For(account) is not { Failed: false } check || !MatchesOffer(choice, check.Pending)) return null;
            _result = null;
            if (card?.ExpiresAt <= _clock.GetUtcNow())
            {
                _result = new(choice.Generation, RateLimitResetUseStatus.NoCredit);
                return RateLimitResetUseStatus.NoCredit;
            }
            var context = new ResetContext(account)
            {
                AccountGeneration = choice.Generation,
                SelectedCredit = card,
                RetryPending = choice.RetryPending
            };
            var result = await _reset.TryUseAsync(card?.Id, confirm, context, _lifetime.Token).ConfigureAwait(false);
            if (result is not null && ReferenceEquals(choice.Generation, _monitor.AccountGeneration))
            {
                _result = new(choice.Generation, result.Status);
            }
            return result?.Status;
        }
        finally
        {
            lock (_gate) _manual = null;
            _changed();
            completion.TrySetResult();
        }
    }

    private static bool MatchesOffer(ManualResetChoice choice, PendingReset? pending)
    {
        if (choice.RetryPending != (pending is not null) ||
            pending is not null && (pending.CreditId != choice.Credit?.Id || pending.Expiry != choice.Credit?.ExpiresAt) ||
            choice.Source.ResetSource?.ResetCredits is not { AvailableCount: > 0 } available) return false;
        return choice.Credit is null
            ? available.Credits is null || choice.RetryPending
            : available.Credits?.Any(item => ReferenceEquals(item, choice.Credit)) == true;
    }

    internal Task StopAsync()
    {
        lock (_gate) return _shutdown ??= DrainAsync();
    }

    private async Task DrainAsync()
    {
        _monitor.AccountChanged -= Invalidate;
        _monitor.RefreshFailed -= Failed;
        _monitor.SnapshotUpdated -= Published;
        _automatic.Changed -= AutoChanged;
        _reset.AvailabilityChanged -= AvailabilityChanged;
        await Task.WhenAll(_lifetime.CancelAsync(), _automatic.DisposeAsync().AsTask(), _manual?.Task ?? Task.CompletedTask)
            .ConfigureAwait(false);
    }

    // Only the host that witnessed a complete shutdown may save opt-ins. A
    // timeout or forced exit leaves the grants disarmed and the request intact.
    internal bool Release(bool clean, bool revoke = false)
    {
        if (_shutdown?.IsCompletedSuccessfully != true || Interlocked.Exchange(ref _released, 1) != 0) return false;
        try
        {
            if (revoke)
            {
                // Flush guards for already-sent requests even when opt-ins are
                // withdrawn. A failed flush must never skip grant revocation.
                bool saved = _automatic.SaveAfterSourceDisabled();
                bool cleared = MacSourceStore.ClearGrants(_files);
                return saved && cleared;
            }
            return !clean || _automatic.SaveForCleanExit();
        }
        finally
        {
            _files.Dispose();
            _lifetime.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        Release(clean: false);
    }
}
