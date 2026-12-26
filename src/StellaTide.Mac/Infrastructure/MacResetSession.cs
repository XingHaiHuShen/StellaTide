using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;
using StellaTide.MacCheck;

namespace StellaTide.Mac.Infrastructure;

// A single fresh quota read and at most one write share the same process.
// A lost connection always requires a new preflight, even for a retry.
internal sealed class MacResetSession(
    Func<JsonRpcConnection, CancellationToken, Task<UsageSnapshot>> read,
    Func<string, bool> isCurrent, Action accountUpdated, CancellationToken selection) : IResetSession
{
    private readonly Lock _gate = new();
    private readonly JsonRpcConnection _rpc = new();
    private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(selection);
    private Task<UsageSnapshot>? _preflight;
    private Task<JsonElement>? _write;
    private Task? _shutdown;

    public Task<UsageSnapshot> ReadUsageAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            if (_preflight is not null) throw new InvalidOperationException("Reset.PreflightAlreadyStarted");
            _rpc.NotificationReceived += OnNotification;
            return _preflight = Task.Run(async () =>
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
                return await read(_rpc, request.Token).ConfigureAwait(false);
            }, cancellationToken);
        }
    }

    private void OnNotification(object? sender, string method)
    {
        if (method == "account/updated" && !_lifetime.IsCancellationRequested) accountUpdated();
    }

    internal Task<JsonElement> RequestGuardedAsync(string method, object parameters, Action beforeSend,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(beforeSend);
        if (method != "account/rateLimitResetCredit/consume") throw new InvalidOperationException("Reset.Unsupported");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            if (_preflight is not { IsCompletedSuccessfully: true } || _write is not null)
                throw new ResetAccountChangedException();
            return _write = Task.Run(() => SendAsync(method, parameters, beforeSend, cancellationToken), cancellationToken);
        }
    }

    private async Task<JsonElement> SendAsync(string method, object parameters, Action beforeSend,
        CancellationToken cancellationToken)
    {
        var key = (await _preflight!.ConfigureAwait(false)).RateLimits.AccountKey;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        void Verify()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (key is null || !isCurrent(key) || !_rpc.IsRunning) throw new ResetAccountChangedException();
            _lifetime.Token.ThrowIfCancellationRequested();
        }

        Verify();
        try
        {
            return await _rpc.RequestAsync(method, parameters, request.Token, () =>
            {
                // Serialization and acquiring the write lock may outlive the account.
                Verify();
                beforeSend();
            }).ConfigureAwait(false);
        }
        catch (ResetAccountChangedException) { throw; }
        catch (ResetCreditUnavailableException) { throw; }
        // Automatic consent or the expiry window can be revoked by the guard
        // before cancellation reaches this request's linked token.
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            // Transport errors may quote the card ID or idempotency key.
            throw new InvalidOperationException($"Reset.{CodexCheck.Classify(error)}");
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_shutdown ??= StopAsync());
    }

    private async Task StopAsync()
    {
        _rpc.NotificationReceived -= OnNotification;
        await _lifetime.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        Task? pending = (Task?)_write ?? _preflight;
        if (pending is not null) await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await CodexProbe.CloseAsync(_rpc).ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
