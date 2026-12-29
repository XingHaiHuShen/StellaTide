using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;
using StellaTide.Localization;
using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Mac.Views;
using StellaTide.MacCheck;
using StellaTide.MacCheck.Tests;

namespace StellaTide.Mac.Tests;

public sealed class MacLocalTokenUsageSourceTests : IDisposable
{
    private static readonly DateOnly Day = new(2026, 12, 9);
    private static readonly DateTime Written = new(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("stellatide-local-tokens-");
    private string Home => MacBundleVerifierCheck.PhysicalPath(_root.FullName);

    private sealed class Clock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => new(2026, 2, 3, 10, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public void OnlyEnabledConsumersReadTheLocalWindowAndNoDetailsAreWrittenToDisk()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
        var source = new MacLocalTokenUsageSource(Home, zone);
        var old = Written.AddDays(-45);
        var path = Write("sessions", "old", DetailedCount(10, 10));
        File.SetLastWriteTimeUtc(path, old);
        var disabled = source.ReadUsage(Day, Day, false, false, default);
        Assert.Empty(disabled.Daily);
        Assert.Null(disabled.Analysis);
        File.AppendAllText(path, DetailedCount(30, 20));
        File.SetLastWriteTimeUtc(path, old);
        // If the disabled call had enumerated the old file, growth would reactivate it now.
        Assert.Empty(source.ReadUsage(Day, Day, false, true, default).Analysis!.Days);

        File.AppendAllText(path, DetailedCount(40, 10) + DetailedCount(40, 10));
        File.SetLastWriteTimeUtc(path, old);
        var local = source.ReadUsage(Day, Day, false, true, default);
        Assert.Empty(local.Daily);
        var analysis = Assert.IsType<UsageAnalysisSnapshot>(local.Analysis);
        Assert.Equal(QuotaSource.Codex, analysis.Source);
        Assert.Equal(UsageAnalysisScope.Local, analysis.Scope);
        Assert.Equal(Day, analysis.ThroughDate);
        var day = Assert.Single(analysis.Days);
        Assert.Equal(Day, day.Date);
        Assert.Equal(40L, day.Totals.Total);
        Assert.Equal(32L, day.Totals.Input);
        Assert.Equal(20L, day.Totals.CachedInput);
        Assert.Equal(8L, day.Totals.Output);
        var both = source.ReadUsage(Day, Day, true, true, default);
        Assert.Equal(new DailyTokenUsage(Day, 40), Assert.Single(both.Daily));
        Assert.Equal(day, Assert.Single(both.Analysis!.Days));
        Assert.Empty(source.ReadUsage(Day.AddDays(1), Day.AddDays(1), false, true, default).Analysis!.Days);
        Assert.Equal([path], Directory.GetFiles(Home, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void EnablingAnalysisRebuildsWithinOneSharedBudgetAndReleasesDetailsOnStop()
    {
        var path = Write("sessions", "large", DetailedCount(10, 10));
        using (var stream = File.OpenWrite(path))
        {
            stream.Position = LocalTokenIndex.RolloutByteLimit - 1;
            stream.WriteByte((byte)'\n');
            stream.Write(Encoding.UTF8.GetBytes(DetailedCount(30, 20)));
        }
        File.SetLastWriteTimeUtc(path, Written);
        using var stop = new CancellationTokenSource();
        var cancelOnOpen = false;
        var source = new MacLocalTokenUsageSource(Home, TimeZoneInfo.Utc, file =>
        {
            if (cancelOnOpen) stop.Cancel();
            return MacActivityFiles.OpenRollout(file);
        });
        var yesterday = Day.AddDays(-1);
        LocalTokenReading Read(bool activity) => source.ReadUsage(yesterday, Day, activity, true, default);
        Assert.Equal(10L, Assert.Single(source.ReadRecent(yesterday, Day, default)).Tokens);
        Assert.Equal(30L, Assert.Single(source.ReadRecent(yesterday, Day, default)).Tokens);
        var rebuilding = Read(true);
        Assert.Equal(30L, Assert.Single(rebuilding.Daily).Tokens);
        Assert.True(rebuilding.Analysis!.IsPartial);
        Assert.Equal(10L, Assert.Single(rebuilding.Analysis.Days).Totals.Total);
        var complete = Read(false);
        Assert.Empty(complete.Daily);
        Assert.False(complete.Analysis!.IsPartial);
        Assert.Equal(30L, Assert.Single(complete.Analysis.Days).Totals.Total);
        source.ClearAnalysis();
        Assert.Equal(30L, Assert.Single(source.ReadRecent(yesterday, Day, default)).Tokens);
        Assert.True(Read(true).Analysis!.IsPartial);
        var activity = source.ReadUsage(yesterday, Day, true, false, default);
        Assert.Null(activity.Analysis);
        Assert.Equal(30L, Assert.Single(activity.Daily).Tokens);
        cancelOnOpen = true;
        Assert.Throws<OperationCanceledException>(() => source.ReadUsage(yesterday, Day, true, true, stop.Token));
        cancelOnOpen = false;
        Assert.Equal(30L, Assert.Single(source.ReadRecent(yesterday, Day, default)).Tokens);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void RebuildingAnalysisKeepsOnlyAVerifiedChartUntilItCatchesUp(
        bool changeOldTail, bool switchBack, bool cancelOnAppend)
    {
        var path = Write("sessions", "growing", DetailedCount(10, 10));
        const int oldTail = 2 * LocalTokenIndex.RolloutByteLimit;
        using (var file = File.OpenWrite(path))
        {
            file.Position = oldTail - 1;
            file.WriteByte((byte)'\n');
            file.Write(Encoding.UTF8.GetBytes(DetailedCount(30, 20)));
        }
        using var stop = new CancellationTokenSource();
        var cancelOnOpen = false;
        var source = new MacLocalTokenUsageSource(Home, TimeZoneInfo.Utc, file =>
        {
            if (cancelOnOpen) stop.Cancel();
            return MacActivityFiles.OpenRollout(file);
        });
        LocalTokenReading Read(bool analysis) => source.ReadUsage(Day.AddDays(-1), Day, true, analysis, default);

        Assert.Equal(10L, Assert.Single(Read(false).Daily).Tokens);
        Assert.Equal(10L, Assert.Single(Read(false).Daily).Tokens);
        Assert.Equal(30L, Assert.Single(Read(false).Daily).Tokens);
        Assert.Equal(30L, Assert.Single(Read(true).Daily).Tokens);

        // A rewrite beyond the first two passes must invalidate the chart even
        // when the detail cursor's shorter prefix still matches and the log grew.
        if (changeOldTail)
        {
            using var file = File.OpenWrite(path);
            file.Position = oldTail;
            file.Write(Encoding.UTF8.GetBytes(DetailedCount(20, 10)));
        }
        File.AppendAllText(path, DetailedCount(changeOldTail ? 30 : 40, 10));
        if (cancelOnAppend)
        {
            cancelOnOpen = true;
            Assert.Throws<OperationCanceledException>(() =>
                source.ReadUsage(Day.AddDays(-1), Day, true, true, stop.Token));
            cancelOnOpen = false;
            // Disabling analysis cancels its in-flight read. The chart can resume
            // at its own boundary only if that older prefix is still valid.
            if (changeOldTail)
            {
                Assert.Equal(10L, Assert.Single(Read(false).Daily).Tokens);
                Assert.Equal(10L, Assert.Single(Read(false).Daily).Tokens);
            }
            Assert.Equal(changeOldTail ? 30L : 40L, Assert.Single(Read(false).Daily).Tokens);
            return;
        }
        var rebuilding = Read(true);
        Assert.True(rebuilding.Analysis!.IsPartial);
        Assert.Equal(10L, Assert.Single(rebuilding.Analysis.Days).Totals.Total);
        Assert.Equal(changeOldTail ? 10L : 30L, Assert.Single(rebuilding.Daily).Tokens);
        var finished = Read(!switchBack);
        Assert.Equal(changeOldTail ? 30L : 40L, Assert.Single(finished.Daily).Tokens);
        if (switchBack) Assert.Null(finished.Analysis);
        else
        {
            Assert.False(finished.Analysis!.IsPartial);
            Assert.Equal(changeOldTail ? 30L : 40L, Assert.Single(finished.Analysis.Days).Totals.Total);
        }
    }

    private static string DetailedCount(long total, long last) =>
        JsonSerializer.Serialize(new
        {
            timestamp = "2026-12-08T16:00:00Z",
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new { total_token_usage = Breakdown(total), last_token_usage = Breakdown(last) }
            }
        }) + "\n";

    private static object Breakdown(long count) => new
    {
        total_tokens = count, input_tokens = count * 8 / 10, cached_input_tokens = count / 2,
        cache_write_input_tokens = 0, output_tokens = count / 5, reasoning_output_tokens = 0
    };

    [Fact]
    public async Task HomePanelCombinesRealWorkerResultsFromSyntheticCliAndLogsWithoutAFileCache()
    {
        var active = Write("sessions", "active", Count(55, 55, "2026-02-01T12:00:00Z") +
            Count(67, 12, "2026-02-02T12:00:00Z"));
        var archived = Write("archived_sessions", "archived", Count(99, 99, "2026-02-03T12:00:00Z"));
        var local = new MacLocalTokenUsageSource(Home, TimeZoneInfo.Utc);
        var clock = new Clock();
        var now = clock.GetUtcNow();
        var changes = Channel.CreateUnbounded<bool>();
        var reading = new Reading();
        bool quota = true;
        await using var provider = new MacUsageProvider(_ => new(CliSource.Path, "codex", true, false),
            (_, argument) => quota ? FakeCli.Launch(argument == "--version" ? "version" : "normal")
                : FakeCli.Launch("--token-cli", "normal"));
        await using var plugins = new MacPanelPlugins(0, _ => { }, _ => Assert.Fail());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        plugins.StartTokens((modules, allowed) => new TokenActivityMonitor(QuotaSource.Codex, modules,
            allowed ? provider.CreateAccountTokenSource : null, local.ReadUsage, clock, Timeout.InfiniteTimeSpan),
            () => changes.Writer.TryWrite(true));
        async Task<TokenHistory> WaitForHistory(bool account)
        {
            while (true)
            {
                plugins.Publish(reading);
                var history = plugins.Tokens(now)!.Value.History;
                if (history.Days[^1].Fraction == 1 && (history.Metrics[0].Value != "—") == account) return history;
                await changes.Reader.ReadAsync(timeout.Token);
            }
        }

        var initial = await WaitForHistory(false);
        Assert.Equal(Strings.Format("Token_Count", "55"), initial.Days[^3].Value);
        var snapshot = await provider.ReadUsageAsync(timeout.Token);
        quota = false;
        reading = reading.Success(snapshot, provider.LastReport);
        var merged = await WaitForHistory(true);
        Assert.Equal(Strings.Format("Token_Count", "0"), merged.Days[^3].Value);
        Assert.Equal(Strings.Format("Token_Count", "17"), merged.Days[^2].Value);
        Assert.Equal(Strings.Format("Token_Count", "99"), merged.Days[^1].Value);
        Assert.Equal(123456789.ToString("N0", CultureInfo.CurrentCulture), merged.Metrics[0].Value);
        var panel = PanelLayout.Build(QuotaPanel.From(reading, MenuMode.FiveHours, plugins.Overview(now)),
            reading, false, null, false, tokens: plugins.Tokens(now));
        Assert.Same(merged, Assert.Single(panel.Parts.OfType<TokenPanel>()).History);
        Assert.Single(panel.Parts.OfType<Meter>());
        plugins.SetEnabled(PluginOption.TokenActivity.Id, false);
        Assert.Null(plugins.Tokens(now));
        Assert.NotNull(plugins.Overview(now));
        Assert.Equal(new[] { active, archived }.Order(), Directory.GetFiles(Home, "*", SearchOption.AllDirectories).Order());
    }

    [Fact]
    public void MissingLogsAndCancelledScansNeverCreateFilesOrNeedHooks()
    {
        var source = new MacLocalTokenUsageSource(Home, TimeZoneInfo.Utc);
        Assert.Empty(source.ReadRecent(Day, Day, default));
        Assert.Empty(source.ReadRecent(Day.AddDays(1), Day, default));
        Assert.Throws<OperationCanceledException>(() => source.ReadRecent(Day, Day, new(true)));
        Assert.Empty(_root.EnumerateFileSystemInfos());
    }

    [Fact]
    public void ResumesPartialEventsByLocalDayAndRebuildsWhenTheWindowExpands()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
        var source = new MacLocalTokenUsageSource(Home, zone);
        var yesterday = Day.AddDays(-1);
        var next = Count(17, 7, "2026-12-08T16:00:00Z");
        var path = Write("sessions/2026/11/01", "continued", Count(10, 10, "2026-12-08T15:59:59Z") + next[..55]);
        Assert.Equal(new DailyTokenUsage(yesterday, 10), Assert.Single(source.ReadRecent(yesterday, Day, default)));
        File.AppendAllText(path, next[55..] + next);
        File.SetLastWriteTimeUtc(path, Written);
        Assert.Equal(new DailyTokenUsage(Day, 7), Assert.Single(source.ReadRecent(Day, Day, default)));
        Assert.Equal([new DailyTokenUsage(yesterday, 10), new DailyTokenUsage(Day, 7)],
            source.ReadRecent(yesterday, Day, default));
        Assert.Equal([path], Directory.GetFiles(Home, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void RechecksActiveAndArchivedCopiesAndDropsTheLastDeletedCopy()
    {
        var source = new MacLocalTokenUsageSource(Home, TimeZoneInfo.Utc);
        long Total() => Assert.Single(source.ReadRecent(Day, Day, default)).Tokens;
        var active = Write("sessions", "moved", Count(10, 10));
        Assert.Equal(10, Total());
        var archive = Write("archived_sessions", "moved", Count(10, 10) + Count(13, 3));
        Assert.Equal(13, Total());
        File.SetLastWriteTimeUtc(active, Written.AddMinutes(1));
        Assert.Equal(10, Total());
        File.Delete(active);
        Assert.Equal(13, Total());
        File.Delete(archive);
        Assert.Empty(source.ReadRecent(Day, Day, default));
    }

    [Fact]
    public void AChangedPrefixOrTruncationReplacesPreviousTotals()
    {
        var source = new MacLocalTokenUsageSource(Home, TimeZoneInfo.Utc);
        long Total() => Assert.Single(source.ReadRecent(Day, Day, default)).Tokens;
        Write("sessions", "live", Count(10, 10));
        Assert.Equal(10, Total());
        Write("sessions", "live", Count(20, 20) + Count(27, 7));
        Assert.Equal(27, Total());
        Write("sessions", "live", Count(3, 3));
        Assert.Equal(3, Total());
    }

    [Fact]
    public void UnchangedLargeRolloutContinuesAcrossThePerFileBudget()
    {
        var path = Write("sessions", "large", Count(10, 10));
        using (var stream = File.OpenWrite(path))
        {
            stream.Position = LocalTokenIndex.RolloutByteLimit - 64;
            stream.WriteByte((byte)'\n');
            stream.Write(Encoding.UTF8.GetBytes(Count(13, 3)));
        }
        File.SetLastWriteTimeUtc(path, Written);
        var source = new MacLocalTokenUsageSource(Home, TimeZoneInfo.Utc);
        long Total() => Assert.Single(source.ReadRecent(Day, Day, default)).Tokens;
        Assert.Equal(10, Total());
        Assert.Equal(13, Total());
        Assert.Equal(13, Total());
    }

    [Fact]
    public void AFullPassDefersOlderLogsAndCancellationLeavesThemForTheNextPass()
    {
        const int filesPerPass = LocalTokenIndex.ScanByteLimit / LocalTokenIndex.RolloutByteLimit;
        var source = new MacLocalTokenUsageSource(Home, TimeZoneInfo.Utc);
        var original = Write("sessions", "older", Count(20, 20));
        Assert.Equal(20, Assert.Single(source.ReadRecent(Day, Day, default)).Tokens);
        File.Delete(original);
        for (int i = 0; i < filesPerPass; i++)
        {
            var path = Write("sessions", $"large-{i}", Count(1, 1));
            using (var stream = File.OpenWrite(path)) stream.SetLength(LocalTokenIndex.RolloutByteLimit);
            File.SetLastWriteTimeUtc(path, Written);
        }
        var older = Write("archived_sessions", "older", Count(50, 50));
        File.SetLastWriteTimeUtc(older, Written.AddMinutes(-1));
        Assert.Equal(filesPerPass, Assert.Single(source.ReadRecent(Day, Day, default)).Tokens);
        Assert.Throws<OperationCanceledException>(() => source.ReadRecent(Day, Day, new(true)));
        Assert.Equal(filesPerPass + 50, Assert.Single(source.ReadRecent(Day, Day, default)).Tokens);
    }

    [Fact]
    public void ContinuedActivitySurvivesTheDayItsFileTimestampAgesOutOfTheWindow()
    {
        var source = new MacLocalTokenUsageSource(Home, TimeZoneInfo.Utc);
        var firstDay = Day.AddDays(-27);
        var cutoff = firstDay.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var path = Write("sessions", "edge", Count(3, 3, "2026-10-01T03:00:00Z"));
        File.SetLastWriteTimeUtc(path, cutoff);
        Assert.Empty(source.ReadRecent(firstDay, Day, default));
        File.AppendAllText(path, Count(45, 42));
        File.SetLastWriteTimeUtc(path, cutoff);
        Assert.Equal(42, Assert.Single(source.ReadRecent(firstDay, Day, default)).Tokens);
        Assert.Equal(42, Assert.Single(source.ReadRecent(firstDay.AddDays(1), Day.AddDays(1), default)).Tokens);
        Assert.Empty(source.ReadRecent(Day.AddDays(1), Day.AddDays(28), default));
    }

    [Fact]
    public void OldRolloutsRequireGrowthAtTheSamePathAndStillUseEventDates()
    {
        var old = Written.AddDays(-45);
        var source = new MacLocalTokenUsageSource(Home, TimeZoneInfo.Utc);
        var path = Write("sessions", "old", Count(500, 500, "2026-10-20T12:00:00Z"));
        File.SetLastWriteTimeUtc(path, old);
        File.SetLastWriteTimeUtc(Write("archived_sessions", "old", Count(980, 980) + Count(990, 10)), old);
        Assert.Empty(source.ReadRecent(Day, Day, default));
        Assert.Empty(source.ReadRecent(Day, Day, default));
        File.AppendAllText(path, Count(542, 42));
        File.SetLastWriteTimeUtc(path, old);
        Assert.Equal(42, Assert.Single(source.ReadRecent(Day, Day, default)).Tokens);
        Assert.Equal(42, Assert.Single(source.ReadRecent(Day, Day, default)).Tokens);
        File.Delete(path);
        Assert.Empty(source.ReadRecent(Day, Day, default));
    }

    [Fact]
    public void ReusedNamesStillResolveTheCurrentDirectoryAndExactCase()
    {
        var source = new MacLocalTokenUsageSource(Home, TimeZoneInfo.Utc);
        var original = Write("sessions", "Same", Count(10, 10));
        Assert.Equal(10, Assert.Single(source.ReadRecent(Day, Day, default)).Tokens);
        File.Delete(original);
        Write("archived_sessions", "SAME", Count(20, 20));
        Assert.Equal(20, Assert.Single(source.ReadRecent(Day, Day, default)).Tokens);
        Assert.Equal(20, Assert.Single(source.ReadRecent(Day, Day, default)).Tokens);
    }

    [Fact]
    public void DiscoveryRejectsOtherRootsAndOldFilesButAllowsOneDayForTimeZoneDifferences()
    {
        var source = new MacLocalTokenUsageSource(Home, TimeZoneInfo.Utc);
        Write("outside", "unrelated", Count(10, 10));
        var cutoff = Day.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Write("sessions", "expired", Count(20, 20)), cutoff.AddMinutes(-1));
        File.SetLastWriteTimeUtc(Write("sessions", "edge", Count(30, 30)), cutoff);
        Assert.Equal(30, Assert.Single(source.ReadRecent(Day, Day, default)).Tokens);
        Assert.Empty(source.ReadRecent(Day.AddDays(1), Day.AddDays(1), default));
    }

    private sealed class DarwinFactAttribute : FactAttribute
    {
        public DarwinFactAttribute()
        {
            if (!OperatingSystem.IsMacOS()) Skip = "Requires native Darwin file metadata and permissions.";
        }
    }

    [DarwinFact]
    public void MacChangeTimeDetectsSameSizeEditsOutsideAllPrefixSamples()
    {
        string Log(int value) => new string('a', 500) + "\n" + Count(value, value) + new string('b', 5000) + "\n";
        var path = Write("sessions", "rewritten", Log(12));
        var before = DarwinFile.LStat(path);
        using (var stream = MacActivityFiles.OpenRollout(path))
        {
            var opened = DarwinFile.Stat(stream.SafeFileHandle);
            Assert.Equal((before.ChangeSeconds, before.ChangeNanoseconds),
                (opened.ChangeSeconds, opened.ChangeNanoseconds));
            Assert.InRange(opened.ChangeNanoseconds, 0, 999_999_999);
            Assert.InRange(opened.ChangeSeconds, DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds(),
                DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds());
        }
        var source = new MacLocalTokenUsageSource(Home, TimeZoneInfo.Utc);
        Assert.Equal(12, Assert.Single(source.ReadRecent(Day, Day, default)).Tokens);
        Write("sessions", "rewritten", Log(42));
        var after = DarwinFile.LStat(path);
        Assert.Equal(before.Inode, after.Inode);
        Assert.NotEqual((before.ChangeSeconds, before.ChangeNanoseconds), (after.ChangeSeconds, after.ChangeNanoseconds));
        Assert.Equal(Written, File.GetLastWriteTimeUtc(path));
        Assert.Equal(42, Assert.Single(source.ReadRecent(Day, Day, default)).Tokens);
    }

    [DarwinFact]
    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    public void MacRejectsLinkedOrNewlyWritableFilesAndDirectoriesWithoutHidingSafeLogs()
    {
        var source = new MacLocalTokenUsageSource(Home, TimeZoneInfo.Utc);
        long Total() => Assert.Single(source.ReadRecent(Day, Day, default)).Tokens;
        Write("archived_sessions", "safe", Count(5, 5));
        var privateFile = Write("sessions/2026", "live", Count(10, 10));
        var unrelated = Write("elsewhere", "unrelated", Count(50, 50));
        File.CreateSymbolicLink(Path.Combine(Home, "sessions", "rollout-link.jsonl"), unrelated);
        Directory.CreateSymbolicLink(Path.Combine(Home, "sessions", "link"), Path.GetDirectoryName(unrelated)!);
        Assert.Equal(15, Total());
        var mode = File.GetUnixFileMode(privateFile);
        File.SetUnixFileMode(privateFile, mode | UnixFileMode.GroupWrite);
        Assert.Equal(5, Total());
        File.SetUnixFileMode(privateFile, mode);
        Assert.Equal(15, Total());
        var folder = Path.GetDirectoryName(privateFile)!;
        File.SetUnixFileMode(folder, File.GetUnixFileMode(folder) | UnixFileMode.OtherWrite);
        Assert.Equal(5, Total());
    }

    private string Write(string folder, string name, string contents)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Home, folder));
        var file = Path.Combine(directory.FullName, $"rollout-{name}.jsonl");
        File.WriteAllText(file, contents);
        File.SetLastWriteTimeUtc(file, Written);
        return file;
    }

    private static string Count(long total, long last, string timestamp = "2026-12-09T00:00:00Z") =>
        JsonSerializer.Serialize(new
        {
            timestamp,
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new { total_token_usage = new { total_tokens = total }, last_token_usage = new { total_tokens = last } }
            }
        }) + "\n";

    public void Dispose() => _root.Delete(recursive: true);
}
