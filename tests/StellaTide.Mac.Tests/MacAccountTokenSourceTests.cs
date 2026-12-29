using System.Diagnostics;
using System.IO.Pipes;
using System.Threading.Channels;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Mac.Infrastructure;
using StellaTide.MacCheck;
using StellaTide.MacCheck.Tests;

namespace StellaTide.Mac.Tests;

public sealed class MacAccountTokenSourceTests
{
    private const string Automatic = "/private/" + FakeCli.Marker + "/codex";
    private const string Selected = "/chosen path/bin/codex";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    private static CliLocation Locate(string? path) =>
        new(path is null ? CliSource.Path : CliSource.Override, path ?? Automatic, path is null, false);

    [Fact]
    public async Task EachReadStartsOnlyTheSelectedServerAndLeavesQuotaDiagnosticsAlone()
    {
        var launches = new List<(string, string)>();
        var diagnostics = new List<string>();
        bool quota = true;
        int discoveries = 0;
        await using var provider = new MacUsageProvider(path =>
        {
            discoveries++;
            return Locate(path);
        }, (file, argument) =>
        {
            launches.Add((file, argument));
            return quota ? FakeCli.Launch(argument == "--version" ? "version" : "weekly")
                : FakeCli.Launch("--token-cli", "normal");
        });
        provider.DiagnosticMessage += (_, message) => diagnostics.Add(message);
        await provider.ReadUsageAsync();
        var report = provider.LastReport;
        var location = provider.LastLocation;
        quota = false;
        launches.Clear();

        await using var source = provider.CreateAccountTokenSource();
        Assert.Empty(launches);
        using var timeout = new CancellationTokenSource(Deadline);
        var summary = Assert.IsType<TokenActivitySummary>(await source.ReadAsync(timeout.Token));
        Assert.Equal(123456789, summary.LifetimeTokens);
        Assert.Equal([new DailyTokenUsage(new(2026, 2, 1), 0), new DailyTokenUsage(new(2026, 2, 2), 17)],
            summary.DailyUsage);
        Assert.Same(report, provider.LastReport);
        Assert.Same(location, provider.LastLocation);
        Assert.Equal(1, discoveries);
        Assert.DoesNotContain(FakeCli.Marker, report!.ToJson());
        Assert.DoesNotContain("123456789", report.ToJson());

        provider.SelectExecutable(Selected);
        await using var manual = provider.CreateAccountTokenSource();
        Assert.NotNull(await manual.ReadAsync(timeout.Token));
        Assert.Equal(2, discoveries);
        Assert.Equal([(Automatic, "app-server"), (Selected, "app-server")], launches);
        Assert.Null(provider.LastReport);
        Assert.Null(provider.LastLocation);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task AFailedQuotaReadPreventsNewHistoryLaunchesUntilRecovery()
    {
        string scenario = "network";
        int launches = 0;
        await using var provider = new MacUsageProvider(Locate, (_, argument) =>
        {
            launches++;
            return FakeCli.Launch(argument == "--version" ? "version" : scenario);
        });
        using var timeout = new CancellationTokenSource(Deadline);
        await Assert.ThrowsAsync<IOException>(() => provider.ReadUsageAsync(timeout.Token));
        var before = launches;
        var error = Assert.Throws<InvalidOperationException>(() => provider.CreateAccountTokenSource());
        Assert.Equal("TokenActivity.QuotaUnavailable", error.Message);
        Assert.Equal(before, launches);
        scenario = "normal";
        await provider.ReadUsageAsync(timeout.Token);
        await using var source = provider.CreateAccountTokenSource();
        Assert.Equal(before + 1, launches);
    }

    [Fact]
    public async Task RejectsConflictingHistoryButAcceptsTheSameAccountOrAnOmittedIdentifier()
    {
        string? mode = null;
        await using var provider = new MacUsageProvider(Locate, (_, argument) => mode == null
            ? FakeCli.Launch(argument == "--version" ? "version" : "normal")
            : FakeCli.Launch("--token-cli", mode));
        using var timeout = new CancellationTokenSource(Deadline);
        var quota = await provider.ReadUsageAsync(timeout.Token);
        Assert.NotNull(quota.RateLimits.AccountKey);
        var report = provider.LastReport;
        foreach (var scenario in new[] { "other-account", "empty-other" })
        {
            mode = scenario;
            await using var conflict = provider.CreateAccountTokenSource();
            var error = await Assert.ThrowsAsync<TokenAccountInvalidatedException>(() => conflict.ReadAsync(timeout.Token));
            Assert.Equal("TokenActivity.AccountChanged", error.Message);
            Assert.Null(conflict.AccountKey);
        }
        foreach (var scenario in new[] { "normal", "no-account" })
        {
            mode = scenario;
            await using var source = provider.CreateAccountTokenSource();
            Assert.Equal(123456789, (await source.ReadAsync(timeout.Token))?.LifetimeTokens);
            Assert.Equal(scenario == "normal" ? quota.RateLimits.AccountKey : null, source.AccountKey);
        }
        Assert.Same(report, provider.LastReport);
    }

    private sealed class HistoryClock : TimeProvider
    {
        internal volatile int Day = 2;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => new(2026, 2, Day, 12, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public async Task WithUnidentifiedQuotaOnlyAConflictingHistoryClearsOldTotalsAtMidnight()
    {
        var clock = new HistoryClock();
        var beforeRead = Channel.CreateUnbounded<TokenActivitySummary?>();
        var initial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TokenActivitySummary? latest = null;
        string? mode = null;
        await using var provider = new MacUsageProvider(Locate, (_, argument) =>
        {
            if (mode is not { } reply) return FakeCli.Launch(argument == "--version" ? "version" : "weekly");
            // The account worker processes one reply before opening the next CLI.
            if (reply != "normal") beforeRead.Writer.TryWrite(Volatile.Read(ref latest));
            return FakeCli.Launch("--token-cli", reply);
        });
        using var timeout = new CancellationTokenSource(Deadline);
        Assert.Null((await provider.ReadUsageAsync(timeout.Token)).RateLimits.AccountKey);
        mode = "normal";
        var local = new DailyTokenUsage(new(2026, 2, 1), 42) { Source = TokenUsageSource.Local };
        await using var monitor = new TokenActivityMonitor(QuotaSource.Codex, new(true, false),
            provider.CreateAccountTokenSource, (_, _, _, _, _) => new(QuotaSource.Codex, [local], null),
            clock, TimeSpan.FromMilliseconds(20));
        int failures = 0;
        monitor.DiagnosticMessage += (_, _) => Interlocked.Increment(ref failures);
        monitor.Start(reading =>
        {
            Volatile.Write(ref latest, reading.Activity);
            if (reading.Activity?.LifetimeTokens != null) initial.TrySetResult();
        });
        await initial.Task.WaitAsync(timeout.Token);

        async Task<TokenActivitySummary> StartNextDayAsync(string reply)
        {
            mode = reply;
            clock.Day++;
            return Assert.IsType<TokenActivitySummary>(await beforeRead.Reader.ReadAsync(timeout.Token));
        }

        foreach (var reply in new[] { "empty-same", "empty", "network", "empty-other" })
        {
            var retained = await StartNextDayAsync(reply);
            Assert.Equal(123456789, retained.LifetimeTokens);
            Assert.Equal(new DailyTokenUsage(local.Date, 0), retained.DailyUsage[0]);
        }
        var cleared = await StartNextDayAsync("other-account");
        Assert.Null(cleared.LifetimeTokens);
        Assert.Equal(local, Assert.Single(cleared.DailyUsage));
        Assert.Equal(1, Volatile.Read(ref failures));
    }

    [Fact]
    public async Task EmptyAccountReplyDoesNotInventZeroUsage()
    {
        await using var provider = new MacUsageProvider(Locate, (_, _) => FakeCli.Launch("--token-cli", "empty"));
        await using var source = provider.CreateAccountTokenSource();
        using var timeout = new CancellationTokenSource(Deadline);
        Assert.Null(await source.ReadAsync(timeout.Token));
    }

    [Theory]
    [InlineData("bad-init", "InvalidReply")]
    [InlineData("network", "Network")]
    [InlineData("sign-in", "SignIn")]
    [InlineData("unsupported", "Unsupported")]
    [InlineData("launch", "LaunchFailed")]
    [InlineData("missing", "InvalidOverride")]
    public async Task OnlyAnExplicitAuthenticationFailureSignalsSignOut(string mode, string expected)
    {
        await using var provider = new MacUsageProvider(
            path => mode == "missing" ? new(CliSource.Override, null, false, false) : Locate(path),
            (_, _) => mode switch
            {
                "bad-init" => FakeCli.Launch("bad-init"),
                "launch" => throw new UnauthorizedAccessException(FakeCli.Marker),
                _ => FakeCli.Launch("--token-cli", mode)
            });
        provider.SelectExecutable(Selected);
        await using var source = provider.CreateAccountTokenSource();
        using var timeout = new CancellationTokenSource(Deadline);
        var error = await Record.ExceptionAsync(() => source.ReadAsync(timeout.Token));
        if (mode == "sign-in") Assert.IsType<TokenAccountInvalidatedException>(error);
        else Assert.IsType<InvalidOperationException>(error);
        Assert.Equal($"TokenActivity.{expected}", error.Message);
        Assert.Null(error.InnerException);
        Assert.Null(provider.LastReport);
        Assert.Null(provider.LastLocation);
    }

    [Fact]
    public async Task ACancelledOrSupersededSourceCannotLaunchEvenAfterSwitchingBack()
    {
        int launches = 0;
        await using var provider = new MacUsageProvider(Locate, (_, _) =>
        {
            launches++;
            return FakeCli.Launch("--token-cli", "normal");
        });
        await using var source = provider.CreateAccountTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ReadAsync(new CancellationToken(true)));
        provider.SelectExecutable(Selected);
        provider.SelectExecutable(null);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ReadAsync());
        Assert.Equal(0, launches);
    }

    [Theory]
    [InlineData("selection")]
    [InlineData("late-reply")]
    [InlineData("request")]
    [InlineData("source")]
    [InlineData("provider")]
    public async Task CancellingAnOutstandingRequestClosesItsOwnChild(string reason)
    {
        // Use the same short absolute socket path policy as the handoff, even with a long TMPDIR.
        string name = MacRelaunch.PipeName(Guid.NewGuid());
        using var signal = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var provider = new MacUsageProvider(Locate, (_, _) => FakeCli.Launch("--token-cli", "hold:" + name));
        await using var source = provider.CreateAccountTokenSource();
        using var timeout = new CancellationTokenSource(Deadline);
        using var cancel = new CancellationTokenSource();
        var read = source.ReadAsync(cancel.Token);
        await signal.WaitForConnectionAsync(timeout.Token);
        var bytes = new byte[sizeof(int)];
        await signal.ReadExactlyAsync(bytes, timeout.Token);
        using var child = Process.GetProcessById(BitConverter.ToInt32(bytes));
        Assert.False(read.IsCompleted);
        using var finishSwitch = new ManualResetEventSlim();
        var switching = Task.CompletedTask;
        switch (reason)
        {
            case "selection": provider.SelectExecutable(Selected); break;
            case "late-reply":
                // Hold the selection notification open. The old process can still
                // return valid data before cancellation reaches its request.
                provider.RateLimitsChanged += (_, _) =>
                {
                    signal.WriteByte(1);
                    signal.Flush();
                    if (!finishSwitch.Wait(Deadline)) throw new TimeoutException();
                };
                switching = Task.Run(() => provider.SelectExecutable(Selected));
                break;
            case "request": await cancel.CancelAsync(); break;
            case "source": await source.DisposeAsync().AsTask().WaitAsync(timeout.Token); break;
            case "provider": await provider.DisposeAsync(); break;
        }
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(Deadline));
        }
        finally
        {
            finishSwitch.Set();
            await switching.WaitAsync(Deadline);
        }
        await child.WaitForExitAsync(timeout.Token);
        Assert.Null(provider.LastReport);
        Assert.Null(provider.LastLocation);
    }
}
