using StellaTide.Application;

namespace StellaTide;

// Source selection is serialized by the UI thread. Shutdown may join a pending
// stop synchronously, so no worker here awaits a dispatcher continuation.
internal sealed class WindowsSources : IAsyncDisposable
{
    private readonly Func<SourcePreferences, bool> _save;
    private readonly Func<WindowsCodexRun> _createCodex;
    private readonly Func<bool> _clearGrants;
    private readonly Action<Exception> _report;
    private Task _stopping = Task.CompletedTask;
    private AutoResetService? _unsavedGuards;
    private bool _revocationPending;
    private bool _stopFailed;
    private bool _started;
    private bool _disposed;

    internal WindowsSources((SourcePreferences Preferences, bool Failed) initial,
        Func<SourcePreferences, bool> save, Func<WindowsCodexRun> createCodex, Func<bool> clearGrants,
        AntigravityMonitor antigravity, Action<Exception> report)
    {
        (Preferences, SettingsError) = initial;
        _save = save;
        _createCodex = createCodex;
        _clearGrants = clearGrants;
        _report = report;
        Antigravity = antigravity;
        if (Preferences.CodexEnabled) Codex = CreateRun();
    }

    internal SourcePreferences Preferences { get; private set; }
    internal WindowsCodexRun? Codex { get; private set; }
    internal AntigravityMonitor Antigravity { get; }
    internal bool Busy => !_stopping.IsCompleted;
    internal bool SettingsError { get; private set; }

    private WindowsCodexRun CreateRun()
    {
        var run = _createCodex();
        if (Preferences.CodexWindow is { } window) run.Usage.SetDisplayedLimit(window);
        return run;
    }

    internal void Start()
    {
        if (_disposed || _started) return;
        _started = true;
        Codex?.Start();
        Antigravity.Configure(Preferences);
    }

    internal bool TryChange(SourcePreferences next)
    {
        if (_disposed || Busy) return false;
        var enabling = next.CodexEnabled && Codex == null;
        // Clear grants before persisting an enable too: the previous shutdown
        // could have been interrupted just after persisting "off".
        bool Commit()
        {
            if (enabling && !FinishRevocation(force: true)) return false;
            return Codex != null && !next.CodexEnabled
                ? Codex.TryDisable(() => _save(next)) : _save(next);
        }
        if (!Commit())
        {
            SettingsError = true;
            return false;
        }

        Preferences = next;
        SettingsError = false;
        if (!next.CodexEnabled && Codex is { } previous)
        {
            Codex = null;
            _stopping = RetireAsync(previous);
        }
        else if (enabling)
        {
            Codex = CreateRun();
            if (_started) Codex.Start();
        }
        else if (next.CodexWindow is { } window)
        {
            Codex?.Usage.SetDisplayedLimit(window);
        }
        if (_started) Antigravity.Configure(next);
        return true;
    }

    private async Task RetireAsync(WindowsCodexRun previous)
    {
        try { await previous.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error)
        {
            _report(error);
            _stopFailed = true;
        }
        _unsavedGuards = previous.Automatic;
        FinishRevocation(force: true);
    }

    // A locked preference file may become writable between disabling, re-enabling
    // and clean exit. Retry failed writes without restoring any old grants.
    private bool FinishRevocation(bool force)
    {
        if (force || _revocationPending) _revocationPending = !_clearGrants();
        if (_unsavedGuards?.SaveAfterSourceDisabled() == true) _unsavedGuards = null;
        return !_stopFailed && !_revocationPending && _unsavedGuards == null;
    }

    internal async Task CompleteChangeAsync()
    {
        await _stopping;
        if (Codex == null && (_stopFailed || _revocationPending || _unsavedGuards != null)) SettingsError = true;
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        return new(Task.WhenAll(_stopping, Antigravity.DisposeAsync().AsTask(),
            Codex?.DisposeAsync().AsTask() ?? Task.CompletedTask));
    }

    internal bool SaveForCleanExit() => Codex?.Automatic.SaveForCleanExit() ??
        (_stopping.IsCompletedSuccessfully && FinishRevocation(force: false));
}
