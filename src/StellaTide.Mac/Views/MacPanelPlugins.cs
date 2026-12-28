using System.Collections.Concurrent;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Domain;
using StellaTide.Views.ViewModels;

namespace StellaTide.Mac.Views;

// Main-thread owner of the popover's subscriptions. The menu bar still needs
// quota when every section is off, so this feed follows the existing monitor.
internal sealed class MacPanelPlugins : IAsyncDisposable
{
    private readonly DataFeed<UsageSnapshot?> _quota;
    private readonly DataFeed<TokenReadings> _tokens;
    private readonly ConcurrentQueue<Action> _pending = new();
    private Func<TokenModules, bool, IDataSource<TokenReadings>>? _createTokens;
    private Action? _releaseLocal;
    private TokenModules _modules;
    private Action? _changed;
    private object? _accountScope;
    private IDisposable? _tokenSubscription;
    private TokenActivitySummary? _activity;
    private UsageAnalysisSnapshot? _analysis;
    private UsageAnalysisRange _range;
    private TokenChart _chart = new(QuotaSource.Codex);
    private bool _refreshRequested;
    private Reading _reading = new();
    private IDisposable? _overviewSubscription;
    private IReadOnlyList<UsageWindow>? _overview;
    private IDisposable? _creditsSubscription;
    private CreditDetails? _credits;

    internal PluginCatalog Catalog { get; }

    internal MacPanelPlugins(long disabledMask, Action<PluginSelection> save, Action<Exception> reportError,
        ISessionActivityPlugin? sessionActivity = null)
    {
        _quota = new(null, reportError);
        _tokens = new(() => _createTokens!(_modules, _accountScope != null), action =>
        {
            _pending.Enqueue(action);
            _changed!();
        }, reportError);
        var selection = disabledMask is >= 0 and <= int.MaxValue ? new PluginSelection((int)disabledMask) : default;
        Catalog = new(selection, save,
            new PluginRegistration(PluginOption.Overview, _quota),
            new PluginRegistration(PluginOption.CreditsAndLimits, _quota),
            new PluginRegistration(PluginOption.TokenActivity, _tokens),
            new PluginRegistration(PluginOption.UsageAnalysis, _tokens))
        {
            SessionActivity = sessionActivity
        };
        Catalog.SelectionChanged += ApplySelection;
        ApplySelection();
    }

    // A replacement app must finish its launch handshake before any optional reads.
    internal void StartTokens(Func<TokenModules, bool, IDataSource<TokenReadings>> createTokens,
        Action changed, Action? releaseLocal = null)
    {
        _changed = changed;
        _createTokens = createTokens;
        _releaseLocal = releaseLocal;
        ApplySelection();
    }

    internal void SetEnabled(int id, bool enabled)
    {
        if (Catalog.Options.Any(option => option.Id == id))
            Catalog.Select(Catalog.Selection.WithEnabled(id, enabled));
    }

    private void ApplySelection()
    {
        if (Catalog.Selection.IsEnabled(PluginOption.Overview.Id))
        {
            _overviewSubscription ??= _quota.Subscribe(snapshot => _overview = snapshot?.GeneralWindows ?? []);
        }
        else
        {
            _overviewSubscription?.Dispose();
            _overviewSubscription = null;
            _overview = null;
        }
        if (Catalog.Selection.IsEnabled(PluginOption.CreditsAndLimits.Id))
        {
            _creditsSubscription ??= _quota.Subscribe(snapshot => _credits = snapshot?.ReadOnlyDetails);
        }
        else
        {
            _creditsSubscription?.Dispose();
            _creditsSubscription = null;
            _credits = null;
        }
        var next = TokenModules.From(Catalog.Selection);
        if (next != _modules)
        {
            if (!_modules.Activity || !next.Activity || !TokenActivityMonitor.ChangeAnalysis(_tokens, next.Analysis))
                StopTokens();
            _modules = next;
            if (!next.Activity) _chart = new(QuotaSource.Codex);
            if (!next.Analysis) _range = UsageAnalysisRange.Today;
            if (next == default) _releaseLocal?.Invoke();
        }
        if (_modules != default) SubscribeTokens();
    }

    private void SubscribeTokens()
    {
        if (_createTokens == null) return;
        // A transient failure may keep an existing subscription, but enabling
        // during an outage must wait for fresh quota before opening a new one.
        var scope = _modules.Activity ? _reading.AccountScope : null;
        if (!ReferenceEquals(scope, _accountScope) && (_reading.Failed || _reading.Refreshing)) scope = null;
        if (_tokenSubscription != null && ReferenceEquals(scope, _accountScope)) return;
        StopTokens();
        _accountScope = scope;
        _tokenSubscription = _tokens.Subscribe(reading =>
        {
            reading = reading.For(QuotaSource.Codex);
            _activity = reading.Activity;
            _analysis = reading.Analysis;
        });
    }

    private void StopTokens()
    {
        _tokenSubscription?.Dispose();
        _tokenSubscription = null;
        _accountScope = null;
        _activity = null;
        _analysis = null;
        _chart.Clear();
        _refreshRequested = false;
    }

    internal void RequestRefreshAfterQuota() => _refreshRequested = _tokenSubscription != null;

    internal void Publish(Reading reading)
    {
        if (!ReferenceEquals(_reading.Snapshot, reading.Snapshot))
            _quota.Publish(reading.Snapshot);
        _reading = reading;
        // Invalidate the old subscription before draining the worker queue.
        // DataFeed drops replies from that source and serializes the restart.
        if (_tokenSubscription != null) SubscribeTokens();
        while (_pending.TryDequeue(out var deliver)) deliver();
        if (_refreshRequested && !reading.Refreshing)
        {
            _refreshRequested = false;
            // A failed quota refresh can leave an old balance visible. Do
            // not pair it with an unconfirmed new account's history.
            if (!reading.Failed || !_modules.Activity) Catalog.RequestRefresh();
        }
    }

    // Project only for the visible home panel. Labels depend on the current
    // clock even when the latest reading hasn't changed.
    internal QuotaRow[]? Overview(DateTimeOffset now, TimeFormatPreference timeFormat = TimeFormatPreference.Automatic) =>
        _overview?.Select(window => QuotaRow.From(window, now, timeFormat)).ToArray();

    // A failed refresh can keep the same snapshot. Never present its resets
    // as available, even when the user re-enables the module while offline.
    internal CreditDetails? Credits
    {
        get
        {
            if (!_reading.Failed) return _credits;
            if (_reading.Snapshot?.RateLimits.AccountKey == null) return null;
            if (_credits?.Resets == null) return _credits;
            if (_credits is { Balance: null, Spending: null, Models.Count: 0 }) return null;
            return _credits with { Resets = null };
        }
    }

    internal (TokenHistory History, TokenSelection Selection)? Tokens(DateTimeOffset now)
    {
        if (_tokenSubscription == null || !_modules.Activity) return null;
        return _chart.Show(_activity, DateOnly.FromDateTime(now.DateTime));
    }

    internal UsageAnalysisPresentation? Analysis(DateTimeOffset now) =>
        _tokenSubscription != null && _modules.Analysis
            ? UsageAnalysisPresentation.From(_analysis, _range, DateOnly.FromDateTime(now.DateTime))
            : null;

    internal void SelectAnalysisRange(UsageAnalysisRange range)
    {
        if (_modules.Analysis && Enum.IsDefined(range)) _range = range;
    }

    public ValueTask DisposeAsync()
    {
        Catalog.SelectionChanged -= ApplySelection;
        StopTokens();
        _createTokens = null;
        _releaseLocal = null;
        _overviewSubscription?.Dispose();
        _overviewSubscription = null;
        _creditsSubscription?.Dispose();
        _creditsSubscription = null;
        _reading = new();
        _overview = null;
        _credits = null;
        return Catalog.DisposeAsync();
    }
}
