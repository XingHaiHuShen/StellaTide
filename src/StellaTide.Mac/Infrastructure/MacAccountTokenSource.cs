using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;
using StellaTide.MacCheck;

namespace StellaTide.Mac.Infrastructure;

// TokenActivityMonitor owns the request deadline. History never borrows the
// activity connection or changes the quota probe's diagnostic report.
internal sealed class MacAccountTokenSource(
    Func<CliLocation> locate, Func<string, string, ProcessStartInfo> start,
    Func<bool> isCurrent, string? accountKey, CancellationToken selection) : IAccountTokenSource
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(selection);
    private Task? _pending;
    private Task? _shutdown;

    public Task<TokenActivitySummary?> ReadAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            if (_pending is { IsCompleted: false }) throw new InvalidOperationException("TokenActivity.Busy");
            var read = Task.Run(() => ReadCoreAsync(cancellationToken), cancellationToken);
            _pending = read;
            return read;
        }
    }

    private async Task<TokenActivitySummary?> ReadCoreAsync(CancellationToken cancellationToken)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var token = request.Token;
        token.ThrowIfCancellationRequested();
        if (!isCurrent()) throw new OperationCanceledException(token);
        var rpc = new JsonRpcConnection();
        var result = CheckResult.LaunchFailed;
        TokenActivitySummary? summary = null;
        bool accountChanged = false;
        try
        {
            var location = locate();
            if (location.Executable is { } executable)
            {
                var info = start(executable, "app-server");
                token.ThrowIfCancellationRequested();
                rpc.Start(info);
                result = CheckResult.Ready;
                var hello = await rpc.RequestAsync("initialize", new
                {
                    clientInfo = new { name = "stellatide", title = "StellaTide", version = Program.VersionNumber.ToString() },
                    capabilities = new { experimentalApi = true, optOutNotificationMethods = Array.Empty<string>() }
                }, token).ConfigureAwait(false);
                if (hello.ValueKind != JsonValueKind.Object) throw new JsonException();
                await rpc.NotifyAsync("initialized", new { }, token).ConfigureAwait(false);
                var reply = await rpc.RequestAsync("account/usage/read", null, token).ConfigureAwait(false);
                // Some clients omit the history ID. An explicit conflict is
                // evidence of a switch between the two independent CLI reads.
                accountChanged = accountKey != null && CodexRateLimitsParser.ReadAccountKey(reply) is { } key &&
                    key != accountKey;
                if (!accountChanged) summary = CodexTokenUsageParser.Parse(reply);
            }
            else result = location.Source == CliSource.Override ? CheckResult.InvalidOverride : CheckResult.Missing;
        }
        catch (Exception error)
        {
            // Launcher errors can contain paths and RPC errors can quote the entire reply.
            if (result == CheckResult.Ready) result = CodexCheck.Classify(error);
        }
        finally
        {
            try
            {
                // As with the quota probe, a wrapper may leave a child holding a pipe open.
                await rpc.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or Win32Exception or TimeoutException or InvalidOperationException)
            {
            }
        }

        token.ThrowIfCancellationRequested();
        if (!isCurrent()) throw new OperationCanceledException(token);
        if (accountChanged) throw new TokenAccountInvalidatedException("TokenActivity.AccountChanged");
        if (result == CheckResult.SignIn) throw new TokenAccountInvalidatedException("TokenActivity.SignIn");
        if (result != CheckResult.Ready) throw new InvalidOperationException($"TokenActivity.{result}");
        return summary;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_shutdown ??= StopAsync());
    }

    private async Task StopAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        if (_pending is not null) await _pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _lifetime.Dispose();
    }
}
