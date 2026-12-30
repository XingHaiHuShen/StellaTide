using System.IO;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Codex;

// Only supplement an enabled, trusted integration. Turning off the hooks also
// stops local recovery, independently of the Token Activity plugin.
internal sealed class LocalActivityRecovery(string codexHome, IActivityHookSetupService hooks,
    Action<ActivityHookSetupStatus>? accessLost = null, Func<string, FileStream>? openRead = null)
{
    private readonly string _hooksPath = Path.Combine(codexHome, "hooks.json");
    private readonly string _configPath = Path.Combine(codexHome, "config.toml");
    private (DateTime Hooks, DateTime Config)? _version;
    private DateTime _checkAfter;
    private LocalActivityEventReader? _reader;
    private DateTime _since;
    private bool _wasDisabled;
    private bool _trusted;

    public async Task<IReadOnlyList<CodexActivitySignal>> ReadAsync(
        DateTime startedAtUtc, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(_hooksPath))
        {
            Disable();
            _version = null;
            accessLost?.Invoke(new(ActivityHookSetupState.NotInstalled));
            return [];
        }

        var version = CurrentVersion();
        if (_version != version || DateTime.UtcNow >= _checkAfter)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            ActivityHookSetupStatus status;
            try
            {
                status = await hooks.GetStatusAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                (accessLost != null || error is OperationCanceledException && timeout.IsCancellationRequested))
            {
                // Our own deadline must also enter the unavailable backoff on
                // Windows. Caller cancellation still stops the poll immediately.
                status = new(ActivityHookSetupState.InstalledStatusUnavailable, HasInstalledHandlers: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // A reply for the previous configuration cannot authorize a read.
            if (status.LifecycleHooksActive && version != CurrentVersion())
            {
                _version = null;
                _trusted = false;
                return [];
            }
            _version = version;
            _trusted = status.LifecycleHooksActive;
            if (!_trusted) accessLost?.Invoke(status);
            if (!_trusted && status.PreserveRecoveryCursor)
            {
                // Pause while trust cannot be verified, then catch up from the same cursor.
                _checkAfter = DateTime.UtcNow.AddSeconds(15);
                return [];
            }
            _checkAfter = DateTime.UtcNow.AddMinutes(1);
            if (!_trusted)
            {
                Disable();
                return [];
            }
            if (_reader is null)
            {
                _since = _wasDisabled ? DateTime.UtcNow : startedAtUtc;
                _reader = new LocalActivityEventReader(codexHome, openRead);
            }
        }
        return _trusted && _reader is not null ? _reader.ReadChanges(_since, cancellationToken) : [];
    }

    private (DateTime Hooks, DateTime Config) CurrentVersion() =>
        (File.GetLastWriteTimeUtc(_hooksPath), File.GetLastWriteTimeUtc(_configPath));

    private void Disable()
    {
        _reader = null;
        _trusted = false;
        _wasDisabled = true;
    }
}
