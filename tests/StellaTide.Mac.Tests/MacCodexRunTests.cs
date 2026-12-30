using System.Collections.Concurrent;
using StellaTide.Application;
using StellaTide.Mac.Infrastructure;
using StellaTide.MacCheck;
using StellaTide.MacCheck.Tests;

namespace StellaTide.Mac.Tests;

public sealed class MacCodexRunTests
{
    private const string First = "/synthetic/first/codex";
    private const string Second = "/synthetic/second/codex";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
    private readonly ConcurrentQueue<string> _launches = new();
    private string? _automatic = First;
    private bool _missingOverride;
    private MacActivityConnection? _session;

    private CliLocation Locate(string? path) =>
        new(path != null ? CliSource.Override : _automatic == null ? CliSource.Missing : CliSource.Path,
            path == First && _missingOverride ? null : path ?? _automatic, path == null && _automatic != null, false);

    private MacCodexRun CreateRun(bool holdTitle = false)
    {
        var provider = new MacUsageProvider(Locate, (_, argument) =>
            FakeCli.Launch(argument == "--version" ? "version" : "read-only-details"));
        return new(() => { }, _ => Assert.Fail("Unexpected preference write"), provider, createActivity: path =>
        {
            var session = MacActivityConnection.ForQuota(path, Locate, (executable, _) =>
            {
                _launches.Enqueue(executable);
                return FakeCli.Launch("--activity-cli", holdTitle && executable == First ? "hold" : "normal");
            });
            _session = session;
            return new(new Hooks(session), session, _ => new CodexActivityMonitor(new Signals()));
        });
    }

    private static async Task<string?> TitleAsync(MacActivityController activity)
    {
        Assert.NotNull(activity.State.Titles);
        var titles = await activity.State.Titles.ReadAsync([ActivityCli.ThreadId], CancellationToken.None);
        return titles[ActivityCli.ThreadId].Title;
    }

    // Rediscovery can invalidate the current read and queue another one. Wait
    // for the replacement snapshot or the missing-CLI error before checking it.
    private static async Task RefreshAsync(MacCodexRun run, bool manual = false)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Monitor.SnapshotUpdated += _ => completed.TrySetResult();
        run.Monitor.RefreshFailed += _ => completed.TrySetResult();
        if (manual) run.SelectExecutable(Second);
        else await run.Monitor.RefreshAsync();
        await completed.Task.WaitAsync(Deadline);
    }

    [Theory]
    [InlineData("automatic")]
    [InlineData("missing")]
    [InlineData("missing-override")]
    [InlineData("manual")]
    [InlineData("disabled")]
    public async Task QuotaAndTrustMoveTogetherEvenWhenTheAccountStaysTheSame(string change)
    {
        var run = CreateRun();
        await using var monitor = run.Monitor;
        await using var activity = run.Activity;
        await using var resets = run.Resets;
        if (change == "missing-override") run.SelectExecutable(First);
        await monitor.StartAsync();
        await activity.SetEnabledAsync(true, remember: false);
        var account = monitor.AccountKey;
        Assert.NotNull(account);
        Assert.Equal("Name 1", await TitleAsync(activity));
        await RefreshAsync(run);
        Assert.Equal("Name 2", await TitleAsync(activity));
        Assert.Equal(First, Assert.Single(_launches));

        if (change is "missing" or "missing-override")
        {
            if (change == "missing") _automatic = null;
            else _missingOverride = true;
            await RefreshAsync(run);
            await activity.RefreshAsync();
            Assert.Null(run.Provider.LastLocation?.Executable);
            Assert.Null(activity.State.Titles);

            // A timed trust check must not independently select another CLI
            // before the next quota lookup resolves a replacement.
            _automatic = Second;
            _missingOverride = false;
            await activity.RefreshAsync();
            Assert.Null(activity.State.Titles);
            Assert.Equal(First, Assert.Single(_launches));
        }
        if (change == "disabled") await activity.SetEnabledAsync(false, remember: false);
        bool manual = change is "manual" or "missing-override";
        if (!manual) _automatic = Second;
        await RefreshAsync(run, manual);
        if (change == "disabled")
        {
            Assert.Equal(First, Assert.Single(_launches));
            await activity.SetEnabledAsync(true, remember: false);
        }
        else await activity.RefreshAsync();
        Assert.Equal(account, monitor.AccountKey);
        Assert.Equal(Second, run.Provider.LastLocation?.Executable);
        Assert.Equal(manual ? CliSource.Override : CliSource.Path, run.Provider.LastLocation?.Source);
        Assert.Equal("Name 1", await TitleAsync(activity));
        Assert.Equal([First, Second], _launches);
    }

    [Fact]
    public async Task RediscoveryRetiresAnOutstandingTitleAndRechecksTrustWithoutAManualRefresh()
    {
        var run = CreateRun(holdTitle: true);
        await using var monitor = run.Monitor;
        await using var activity = run.Activity;
        await using var resets = run.Resets;
        await monitor.StartAsync();
        await activity.SetEnabledAsync(true, remember: false);
        var reader = activity.State.Titles;
        var pending = TitleAsync(activity);
        var probe = await _session!.RequestAsync("hooks/list", null, CancellationToken.None);
        Assert.Equal(1, probe.GetProperty("pending").GetInt32());
        var switched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        activity.Changed += () =>
        {
            if (activity.State is { Busy: false, Titles: { } next } && next != reader)
                switched.TrySetResult();
        };
        _automatic = Second;
        await RefreshAsync(run);
        await switched.Task.WaitAsync(Deadline);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Deadline));
        Assert.Equal("Name 1", await TitleAsync(activity));
        Assert.Equal([First, Second], _launches);
    }

    [Fact]
    public async Task ExplicitReselectionRetriesOnlyAnUnknownVersionAndKeepsTheAccount()
    {
        int versions = 0;
        var provider = new MacUsageProvider(Locate, (_, argument) => argument == "--version"
            ? FakeCli.Launch(++versions == 1 ? "version-private" : "version")
            : FakeCli.Launch("read-only-details"));
        provider.SelectExecutable(First);
        await using var monitor = new UsageMonitor(provider);
        await monitor.StartAsync();
        var account = monitor.AccountGeneration;
        await monitor.RefreshAsync();
        Assert.Equal(1, versions);
        Assert.Null(provider.LastReport!.CliVersion);
        var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.SnapshotUpdated += _ => updated.TrySetResult();
        provider.SelectExecutable(First);
        await updated.Task.WaitAsync(Deadline);
        Assert.Equal(new Version(0, 123, 4), provider.LastReport!.CliVersion);
        Assert.Same(account, monitor.AccountGeneration);
        provider.SelectExecutable(First);
        await monitor.RefreshAsync();
        Assert.Equal(2, versions);
    }

    private sealed class Hooks(MacActivityConnection session) : IActivityHookSetupService
    {
        public async Task<ActivityHookSetupStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            await session.RequestAsync("hooks/list", null, cancellationToken);
            return new(ActivityHookSetupState.Active, HasInstalledHandlers: true);
        }

        public ActivityHookChangePreview PrepareChange(ActivityHookChangeKind kind) => throw new NotSupportedException();
        public void ApplyChange(ActivityHookChangePreview preview) => throw new NotSupportedException();
    }

    private sealed class Signals : ICodexActivitySignalSource
    {
        public event Action<CodexActivitySignal>? SignalReceived { add { } remove { } }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void AcknowledgeCompletion(CodexActivitySignal start) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
