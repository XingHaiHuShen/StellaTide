using System.Threading.Channels;
using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Tests;

public sealed class AntigravityTokenMonitorTests
{
    private static readonly SourcePreferences Enabled = new(true, true);
    private static readonly TokenModules Both = new(true, true);
    private const QuotaSource Desktop = QuotaSource.Antigravity;

    private static LocalTokenReading Read(DateOnly day, bool activity, bool analysis, long value) =>
        new(Desktop, activity ? [new(day, value)] : [],
            analysis ? new(Desktop, UsageAnalysisScope.Local, day,
                [new(day, TokenSourceProfile.Antigravity.Analyze(new(value, value, 0, null, 0, null), null))]) : null);

    private static Task<AntigravityQuota> Offline(CancellationToken _) =>
        Task.FromException<AntigravityQuota>(new IOException("synthetic failure"));

    [Fact]
    public async Task EnabledModulesShareOneReaderIndependentlyOfCliPathsPinsAndQuotaErrors()
    {
        int created = 0;
        var calls = Channel.CreateUnbounded<(TokenModules Modules, int Days)>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var monitor = new AntigravityMonitor(_ => Offline, createTokens: () =>
        {
            Interlocked.Increment(ref created);
            return (first, last, activity, analysis, _) =>
            {
                calls.Writer.TryWrite((new(activity, analysis), last.DayNumber - first.DayNumber + 1));
                return Read(last, activity, analysis, 45);
            };
        });
        var changed = Channel.CreateUnbounded<bool>();
        monitor.Changed += () => changed.Writer.TryWrite(true);
        async Task WaitUntil(Func<bool> done)
        {
            while (!done()) await changed.Reader.ReadAsync(timeout.Token);
        }
        monitor.SetTokenModules(Both);
        monitor.Configure(SourcePreferences.Legacy);
        monitor.Refresh();
        monitor.SetTokenModules(default);
        monitor.Configure(Enabled);
        await WaitUntil(() => monitor.Current.Error != null);
        Assert.Equal(0, Volatile.Read(ref created));
        Assert.False(calls.Reader.TryRead(out _));

        foreach (var modules in new[] { new TokenModules(true, false), Both, new(false, true) })
        {
            monitor.SetTokenModules(modules);
            Assert.Equal((modules, 28), await calls.Reader.ReadAsync(timeout.Token));
            await WaitUntil(() => (monitor.Tokens.Activity != null) == modules.Activity &&
                (monitor.Tokens.Analysis != null) == modules.Analysis);
            Assert.Equal(Desktop, monitor.Tokens.Source);
            if (modules.Activity) Assert.Equal(45, monitor.Tokens.Activity!.WindowMetrics!.Total);
            if (modules.Analysis) Assert.Equal(45, Assert.Single(monitor.Tokens.Analysis!.Days).Totals.Total);
        }
        monitor.Configure(Enabled.Pin(Desktop) with { AgyPath = "another-cli" });
        monitor.Refresh();
        Assert.Equal((new TokenModules(false, true), 28), await calls.Reader.ReadAsync(timeout.Token));
        Assert.Equal(1, Volatile.Read(ref created));
        monitor.SetTokenModules(default);
        Assert.Equal(new TokenReadings(null, null, Desktop), monitor.Tokens);
        monitor.SetTokenModules(Both);
        Assert.Equal((Both, 28), await calls.Reader.ReadAsync(timeout.Token));
        await WaitUntil(() => monitor.Tokens.Analysis != null);
        Assert.Equal(2, Volatile.Read(ref created));
        monitor.Configure(SourcePreferences.Legacy);
        Assert.Equal(new TokenReadings(null, null, Desktop), monitor.Tokens);
        await monitor.DisposeAsync();
        monitor.Refresh();
        monitor.SetTokenModules(Both);
        monitor.Configure(Enabled);
        Assert.False(calls.Reader.TryRead(out _));
    }

    [Fact]
    public async Task FailedReaderCreationIsRetriedWithoutBlockingSourceChanges()
    {
        int attempts = 0;
        await using var monitor = new AntigravityMonitor(_ => Offline, createTokens: () =>
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new IOException();
            return (_, day, activity, analysis, _) => Read(day, activity, analysis, 100);
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var changes = Channel.CreateUnbounded<bool>();
        monitor.Changed += () => changes.Writer.TryWrite(true);
        monitor.Configure(Enabled);
        monitor.SetTokenModules(Both);
        while (monitor.Tokens.Analysis == null) await changes.Reader.ReadAsync(timeout.Token);
        Assert.True(monitor.Tokens.Analysis.IsPartial);
        Assert.Null(monitor.Tokens.Activity!.WindowMetrics!.Total);
        monitor.Refresh();
        while (monitor.Tokens.Analysis.IsPartial) await changes.Reader.ReadAsync(timeout.Token);
        Assert.Equal(100, monitor.Tokens.Activity.WindowMetrics.Total);
        Assert.Equal(2, Volatile.Read(ref attempts));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingScopeOrSourceDrainsTheOldReaderAndDiscardsLateResults(bool stopSource)
    {
        int calls = 0, created = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = Channel.CreateUnbounded<long>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var release = new ManualResetEventSlim();
        await using var monitor = new AntigravityMonitor(_ => Offline, createTokens: () =>
        {
            Interlocked.Increment(ref created);
            return (_, day, activity, analysis, token) =>
            {
                var attempt = Interlocked.Increment(ref calls);
                if (attempt == 1)
                {
                    using var registration = token.Register(() => cancelled.TrySetResult());
                    started.TrySetResult();
                    release.Wait(timeout.Token);
                }
                return Read(day, activity, analysis, attempt);
            };
        });
        monitor.Changed += () =>
        {
            if (monitor.Tokens.Activity?.WindowMetrics?.Total is { } total) observed.Writer.TryWrite(total);
        };
        monitor.Configure(Enabled);
        monitor.SetTokenModules(Both);
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            if (stopSource)
            {
                monitor.Configure(SourcePreferences.Legacy);
                monitor.Configure(Enabled);
            }
            else
            {
                monitor.SetTokenModules(new(false, true));
                monitor.SetTokenModules(new(true, false));
            }
            await cancelled.Task.WaitAsync(timeout.Token);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Equal(new TokenReadings(null, null, Desktop), monitor.Tokens);
        }
        finally { release.Set(); }
        Assert.Equal(2, await observed.Reader.ReadAsync(timeout.Token));
        Assert.Equal(stopSource, monitor.Tokens.Analysis != null);
        Assert.Equal(stopSource ? 2 : 1, Volatile.Read(ref created));
    }
}
