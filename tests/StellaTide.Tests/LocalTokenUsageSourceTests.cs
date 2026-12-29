using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Tests;

public sealed class LocalTokenUsageSourceTests : IDisposable
{
    private static readonly DateOnly December8 = new(2026, 12, 8);
    private static readonly DateOnly December9 = new(2026, 12, 9);
    private static readonly DateTime FixtureLastWrite = new(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeZoneInfo UtcPlusEight = TimeZoneInfo.CreateCustomTimeZone(
        "Token usage test UTC+08", TimeSpan.FromHours(8), "UTC+08", "UTC+08");
    private readonly string _directory = Directory.CreateTempSubdirectory("StellaTide.Tests.TokenUsage.").FullName;

    [Fact]
    public void AnalysisUsesLocalDatesAndOnlyActivityCanCreateOrUpdateTheTotalsCache()
    {
        var path = WriteRollout("sessions", "analysis", DetailedCount(10, 10), DetailedCount(10, 10));
        var cachePath = Path.Combine(_directory, "token-activity.cache");
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight, cachePath);
        LocalTokenReading Read(bool activity) => source.ReadUsage(December8, December9, activity, true, default);

        var local = Read(false);
        Assert.Empty(local.Daily);
        var analysis = Assert.IsType<UsageAnalysisSnapshot>(local.Analysis);
        Assert.Equal(QuotaSource.Codex, analysis.Source);
        Assert.Equal(UsageAnalysisScope.Local, analysis.Scope);
        Assert.Equal(December9, analysis.ThroughDate);
        var day = Assert.Single(analysis.Days);
        Assert.Equal(December9, day.Date);
        Assert.Equal(10L, day.Totals.Total);
        Assert.Equal(8L, day.Totals.Input);
        Assert.Equal(5L, day.Totals.CachedInput);
        Assert.Equal(2L, day.Totals.Output);
        Assert.False(File.Exists(cachePath));

        var combined = Read(true);
        Assert.Equal(new DailyTokenUsage(December9, 10), Assert.Single(combined.Daily));
        Assert.Equal(day, Assert.Single(combined.Analysis!.Days));
        var bytes = File.ReadAllBytes(cachePath);
        using var document = JsonDocument.Parse(bytes.AsMemory(SHA256.HashSizeInBytes));
        var entry = Assert.Single(document.RootElement.GetProperty("Files").EnumerateObject()).Value;
        Assert.Equal(["Baseline", "Changed", "Created", "Days", "Inherited", "Length", "Revision", "Sample", "Written"],
            entry.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(10L, Assert.Single(entry.GetProperty("Days").EnumerateObject()).Value.GetInt64());

        File.AppendAllText(path, DetailedCount(30, 20) + "\n");
        File.SetLastWriteTimeUtc(path, FixtureLastWrite);
        Assert.Equal(30L, Assert.Single(Read(false).Analysis!.Days).Totals.Total);
        Assert.Equal(bytes, File.ReadAllBytes(cachePath));
        Assert.Equal(30L, Assert.Single(Read(true).Daily).Tokens);
        var saved = new LocalTokenUsageCache(cachePath).Load(
            LocalTokenUsageCache.ScopeFor(_directory, UtcPlusEight), December8, December9);
        Assert.Equal(30L, Assert.Single(saved!.Files.Values).Days[December9]);
    }

    [Fact]
    public void NativeRecordsStayInMemoryWhenTheFileCrossesTheTimeWindowCutoff()
    {
        var path = WriteRollout("sessions", "native",
            """{"type":"session_meta","payload":{"id":"test-thread"}}""",
            JsonSerializer.Serialize(new
            {
                type = "token_usage_record",
                timestamp = "2026-12-09T00:00:00Z",
                payload = new
                {
                    thread_id = "test-thread", response_id = "test-response", model = "gpt-5.4",
                    usage = Breakdown(30), thread_token_usage = Breakdown(30)
                }
            }));
        File.SetLastWriteTimeUtc(path, December8.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var cachePath = Path.Combine(_directory, "token-activity.cache");
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight, cachePath);
        foreach (var firstDay in new[] { December8, December9 })
        {
            var reading = source.ReadUsage(firstDay, firstDay.AddDays(1), true, true, default);
            Assert.Empty(reading.Daily);
            var day = Assert.Single(reading.Analysis!.Days);
            Assert.Equal(December9, day.Date);
            Assert.Equal(30L, day.Totals.Total);
            var saved = new LocalTokenUsageCache(cachePath).Load(
                LocalTokenUsageCache.ScopeFor(_directory, UtcPlusEight), firstDay, firstDay.AddDays(1));
            Assert.Empty(Assert.Single(saved!.Files.Values).Days);
        }
    }

    [Fact]
    public void InheritedUsageMarksAnalysisPartialUntilTheAffectedDayExpires()
    {
        WriteRollout("sessions", "inherited", Count("2026-12-08T02:00:00Z", 50, 10), DetailedCount(60, 10));
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight);
        var both = source.ReadUsage(December8, December9, true, true, default);
        Assert.Equal(10L, Assert.Single(both.Daily).Tokens);
        Assert.True(both.Analysis!.IsPartial);
        Assert.Equal(10L, Assert.Single(both.Analysis.Days).Totals.Total);
        Assert.False(source.ReadUsage(December9, December9, false, true, default).Analysis!.IsPartial);
    }

    [Fact]
    public void RestoredCountsStayVisibleWhileAnalysisRebuildsOncePerPassAndCanBeReleased()
    {
        var path = WriteRollout("sessions", "large", DetailedCount(10, 10));
        using (var stream = File.OpenWrite(path))
        {
            stream.Position = LocalTokenIndex.RolloutByteLimit - 1;
            stream.WriteByte((byte)'\n');
            stream.Write(Encoding.UTF8.GetBytes(DetailedCount(30, 20) + "\n"));
        }
        File.SetLastWriteTimeUtc(path, FixtureLastWrite);
        var cachePath = Path.Combine(_directory, "token-activity.cache");
        var revision = SHA256.HashData("fixture revision"u8);
        var probes = 0;
        using var stop = new CancellationTokenSource();
        var cancelOnOpen = false;
        LocalTokenUsageSource Open() => new(_directory, UtcPlusEight, cachePath, _ =>
        {
            if (cancelOnOpen) stop.Cancel();
            probes++;
            return revision;
        });
        var cold = Open();
        Assert.Equal(10L, Assert.Single(cold.ReadRecent(December9, December9, default)).Tokens);
        Assert.Equal(30L, Assert.Single(cold.ReadRecent(December9, December9, default)).Tokens);

        var source = Open();
        LocalTokenReading Both() => source.ReadUsage(December9, December9, true, true, default);
        var rebuilding = Both();
        Assert.Equal(30L, Assert.Single(rebuilding.Daily).Tokens);
        Assert.True(rebuilding.Analysis!.IsPartial);
        Assert.Equal(10L, Assert.Single(rebuilding.Analysis.Days).Totals.Total);
        var complete = Both();
        Assert.False(complete.Analysis!.IsPartial);
        Assert.Equal(30L, Assert.Single(complete.Analysis.Days).Totals.Total);
        source.ClearAnalysis();
        Assert.Equal(30L, Assert.Single(source.ReadRecent(December9, December9, default)).Tokens);
        Assert.True(Both().Analysis!.IsPartial);
        var activity = source.ReadUsage(December9, December9, true, false, default);
        Assert.Null(activity.Analysis);
        Assert.Equal(30L, Assert.Single(activity.Daily).Tokens);
        cancelOnOpen = true;
        Assert.Throws<OperationCanceledException>(() => source.ReadUsage(December9, December9, true, true, stop.Token));
        cancelOnOpen = false;
        Assert.Equal(30L, Assert.Single(source.ReadRecent(December9, December9, default)).Tokens);

        var independent = Open();
        probes = 0;
        var disabled = independent.ReadUsage(December9, December9, false, false, default);
        Assert.Empty(disabled.Daily);
        Assert.Null(disabled.Analysis);
        Assert.Equal(0, probes);
        var analysisOnly = independent.ReadUsage(December9, December9, false, true, default);
        Assert.Empty(analysisOnly.Daily);
        Assert.True(analysisOnly.Analysis!.IsPartial);
        Assert.Equal(2, probes); // Before and after the bounded read. Restoring the cache would also probe.
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RebuildingAnalysisKeepsOnlyAVerifiedChartUntilItCatchesUp(bool changeOldTail, bool switchBack)
    {
        var path = WriteRollout("sessions", "growing", DetailedCount(10, 10));
        const int oldTail = 2 * LocalTokenIndex.RolloutByteLimit;
        using (var file = File.OpenWrite(path))
        {
            file.Position = oldTail - 1;
            file.WriteByte((byte)'\n');
            file.Write(Encoding.UTF8.GetBytes(DetailedCount(30, 20) + "\n"));
        }
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight);
        LocalTokenReading Read(bool analysis) => source.ReadUsage(December9, December9, true, analysis, default);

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
            file.Write(Encoding.UTF8.GetBytes(DetailedCount(20, 10) + "\n"));
        }
        File.AppendAllText(path, DetailedCount(changeOldTail ? 30 : 40, 10) + "\n");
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
        });

    private static object Breakdown(long count) => new
    {
        total_tokens = count, input_tokens = count * 8 / 10, cached_input_tokens = count / 2,
        cache_write_input_tokens = 0, output_tokens = count / 5, reasoning_output_tokens = 0
    };

    [Fact]
    public void ContinuedActivitySurvivesTheDayItsFileTimestampAgesOutOfTheWindow()
    {
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight);
        var cutoff = December8.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var first = WriteRollout("sessions", "before", Count("2026-12-09T03:00:00Z", 17, 17));
        var second = WriteRollout("sessions", "after", Count("2026-11-01T03:00:00Z", 3, 3));
        File.SetLastWriteTimeUtc(first, cutoff);
        File.SetLastWriteTimeUtc(second, cutoff);
        Assert.Equal(17, Assert.Single(source.ReadRecent(December8, December9, default)).Tokens);
        File.AppendAllText(second, Count("2026-12-09T04:00:00Z", 45, 42) + "\n");
        File.SetLastWriteTimeUtc(second, cutoff);
        Assert.Equal(59, Assert.Single(source.ReadRecent(December9, December9.AddDays(1), default)).Tokens);
        Assert.Equal(59, Assert.Single(source.ReadRecent(December9, December9.AddDays(1), default)).Tokens);
    }

    [Fact]
    public void GrowthReactivatesOnlyTheOldLogThatChangedEvenWhenItsTimestampStaysOld()
    {
        var old = FixtureLastWrite.AddDays(-45);
        var path = WriteRollout("sessions", "old", Count("2026-10-20T12:00:00Z", 500, 500));
        File.SetLastWriteTimeUtc(path, old);
        File.SetLastWriteTimeUtc(WriteRollout("archived_sessions", "ignored",
            Count("2026-12-09T05:00:00Z", 750, 750)), old);
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight);
        Assert.Empty(source.ReadRecent(December8, December9, default));
        Assert.Empty(source.ReadRecent(December8, December9, default));

        File.AppendAllText(path, Count("2026-12-09T04:00:00Z", 517, 17) + "\n");
        File.SetLastWriteTimeUtc(path, old);
        Assert.Equal(new DailyTokenUsage(December9, 17), Assert.Single(source.ReadRecent(December8, December9, default)));
        Assert.Equal(17, Assert.Single(source.ReadRecent(December9, December9, default)).Tokens);
        File.SetLastWriteTimeUtc(path, FixtureLastWrite);
        Assert.Equal(17, Assert.Single(source.ReadRecent(December9, December9, default)).Tokens);
    }

    [Fact]
    public void UsesEventDateForContinuedRolloutsAndCountsEachResponseOnce()
    {
        WriteRollout(Path.Combine("sessions", "2026", "11", "01"), "old",
            Count("2026-12-08T15:59:59Z", 10, 10),
            Count("2026-12-08T16:00:00Z", 23, 13),
            Count("2026-12-08T16:00:01Z", 23, 13),
            """{"timestamp":"2026-12-08T16:00:02Z","type":"event_msg","payload":{"type":"token_count","info":null}}""",
            """{"timestamp":"2026-12-08T16:00:03Z","type":"event_msg","payload":{"type":"token_count","info":{}}""",
            """{"type":"response_item","payload":{"type":"message","content":[{"type":"token_count"}]}}""",
            Count("2026-12-08T16:00:04Z", 27, 4));
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight);

        Assert.Equal(
            new[] { new DailyTokenUsage(December8, 10), new DailyTokenUsage(December9, 17) },
            source.ReadRecent(December8, December9, CancellationToken.None));
    }

    [Fact]
    public void TreatsInheritedOrResetCountersAsBaselinesAndSkipsContextEstimates()
    {
        WriteRollout("sessions", "fork",
            Count("2026-12-08T18:00:00Z", 100, 30),
            Count("2026-12-08T18:00:01Z", 105, 5),
            """
            {"timestamp":"2026-12-08T18:00:02Z","type":"event_msg","payload":{"type":"token_count","info":{"model_context_window":200,"total_token_usage":{"total_tokens":200,"input_tokens":0,"output_tokens":0},"last_token_usage":{"total_tokens":95,"input_tokens":0,"output_tokens":0}}}}
            """,
            Count("2026-12-08T18:00:03Z", 207, 7),
            Count("2026-12-08T18:00:04Z", 11, 11),
            Count("2026-12-08T18:00:05Z", 15, 4));
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight);

        Assert.Equal(new DailyTokenUsage(December9, 16),
            Assert.Single(source.ReadRecent(December9, December9, CancellationToken.None)));
    }

    [Fact]
    public void ResumesAfterAnIncompleteLineAndSkipsOversizeRecords()
    {
        var path = WriteRollout("sessions", "live",
            Count("2026-12-08T18:00:00Z", 10, 10),
            """{"type":"response_item","payload":{"content":""" +
            "\"" + new string('x', 140_000) + "\"}}");
        var next = Count("2026-12-08T18:00:01Z", 17, 7);
        File.AppendAllText(path, next[..75]);
        File.SetLastWriteTimeUtc(path, FixtureLastWrite);
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight);

        Assert.Equal(10, Assert.Single(source.ReadRecent(December9, December9, CancellationToken.None)).Tokens);

        File.AppendAllText(path, next[75..] + "\n");
        File.SetLastWriteTimeUtc(path, FixtureLastWrite);

        Assert.Equal(17, Assert.Single(source.ReadRecent(December9, December9, CancellationToken.None)).Tokens);
        Assert.Equal(17, Assert.Single(source.ReadRecent(December9, December9, CancellationToken.None)).Tokens);
    }

    [Fact]
    public void CountsArchivedAndActiveCopiesOfTheSameRolloutOnce()
    {
        var path = WriteRollout("sessions", "moved", Count("2026-12-08T18:00:00Z", 10, 10));
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight);
        Assert.Equal(10, Assert.Single(source.ReadRecent(December9, December9, CancellationToken.None)).Tokens);

        var archive = Directory.CreateDirectory(Path.Combine(_directory, "archived_sessions"));
        var archivedPath = Path.Combine(archive.FullName, Path.GetFileName(path));
        File.Copy(path, archivedPath);
        Assert.Equal(10, Assert.Single(source.ReadRecent(December9, December9, CancellationToken.None)).Tokens);

        File.Delete(path);
        File.AppendAllText(archivedPath, Count("2026-12-08T18:00:01Z", 13, 3) + "\n");
        File.SetLastWriteTimeUtc(archivedPath, FixtureLastWrite);
        Assert.Equal(13, Assert.Single(source.ReadRecent(December9, December9, CancellationToken.None)).Tokens);
    }

    [Fact]
    public void RechecksCompetingCopiesAndRemovesTheLastDeletedRolloutOnWarmScans()
    {
        var active = WriteRollout("sessions", "duplicate", Count("2026-12-08T18:00:00Z", 10, 10));
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight);
        IReadOnlyList<DailyTokenUsage> Read() => source.ReadRecent(December9, December9, CancellationToken.None);
        Assert.Equal(10, Assert.Single(Read()).Tokens);
        Assert.Equal(10, Assert.Single(Read()).Tokens);

        var archived = WriteRollout("archived_sessions", "duplicate",
            Count("2026-12-08T18:00:00Z", 10, 10),
            Count("2026-12-08T18:00:01Z", 15, 5));
        Assert.Equal(15, Assert.Single(Read()).Tokens);
        File.SetLastWriteTimeUtc(active, FixtureLastWrite.AddMinutes(1));
        Assert.Equal(10, Assert.Single(Read()).Tokens);
        File.Delete(active);
        Assert.Equal(15, Assert.Single(Read()).Tokens);
        File.Delete(archived);
        Assert.Empty(Read());
    }

    [Fact]
    public void ContinuesUnchangedFileBeyondScanBudgetIncludingSplitTokenEvent()
    {
        var path = WriteRollout("sessions", "large", Count("2026-12-08T18:00:00Z", 10, 10));
        using (var stream = File.OpenWrite(path))
        {
            // Split the next event across the 16 MiB per-file read boundary.
            stream.Position = 16 * 1024 * 1024 - 76;
            stream.WriteByte((byte)'\n');
            stream.Write(System.Text.Encoding.UTF8.GetBytes(Count("2026-12-08T18:00:01Z", 17, 7) + "\n"));
        }
        File.SetLastWriteTimeUtc(path, FixtureLastWrite);
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight);
        long Read() => Assert.Single(source.ReadRecent(December9, December9, CancellationToken.None)).Tokens;
        Assert.Equal(10, Read());
        Assert.Equal(17, Read());
        Assert.Equal(17, Read());
    }

    [Fact]
    public void ObservedTruncationInvalidatesCountsEvenIfTheFileRegrowsBeforeOpen()
    {
        var head = new string(' ', 1024);
        var tail = new string(' ', 4096);
        const string time = "2026-12-09T01:00:00Z";
        WriteRollout("sessions", "growing", head, Count(time, 10, 10), tail);
        var regrow = false;
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight, readRevision: _ =>
        {
            // The newer file opens first. The log was truncated during enumeration
            // but all sampled regions match the old file again by the time it opens.
            if (regrow)
            {
                regrow = false;
                WriteRollout("sessions", "growing", head, Count(time, 20, 20), tail, Count(time, 30, 10));
            }
            return null;
        });
        long Read() => Assert.Single(source.ReadRecent(December9, December9, default)).Tokens;
        Assert.Equal(10, Read());
        WriteRollout("sessions", "growing", head);
        var newer = WriteRollout("sessions", "newer", head);
        File.SetLastWriteTimeUtc(newer, FixtureLastWrite.AddMinutes(1));
        regrow = true;
        Assert.Equal(30, Read());
        Assert.False(regrow);
        Assert.Equal(30, Read());
    }

    [Fact]
    public void ReindexesAReplacedFileAndAnExpandedDateRange()
    {
        var path = WriteRollout("sessions", "rotated",
            Count("2026-12-08T15:00:00Z", 10, 10),
            Count("2026-12-08T18:00:00Z", 25, 15));
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight);
        Assert.Equal(15, Assert.Single(source.ReadRecent(December9, December9, CancellationToken.None)).Tokens);

        Assert.Equal(
            new[] { new DailyTokenUsage(December8, 10), new DailyTokenUsage(December9, 15) },
            source.ReadRecent(December8, December9, CancellationToken.None));

        File.WriteAllText(path, Count("2026-12-08T18:00:00Z", 4, 4) + "\n");
        File.SetLastWriteTimeUtc(path, FixtureLastWrite);
        Assert.Equal(new DailyTokenUsage(December9, 4),
            Assert.Single(source.ReadRecent(December8, December9, CancellationToken.None)));
    }

    [Fact]
    public void MissingRolloutDirectoriesReturnNoGuessedZeroDays()
    {
        var source = new LocalTokenUsageSource(_directory, UtcPlusEight);

        Assert.Empty(source.ReadRecent(December8, December9, CancellationToken.None));
        Assert.Throws<OperationCanceledException>(() =>
            source.ReadRecent(December8, December9, new CancellationToken(canceled: true)));
    }

    private string WriteRollout(string folder, string name, params string[] lines)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_directory, folder));
        var path = Path.Combine(directory.FullName, $"rollout-{name}.jsonl");
        File.WriteAllText(path, string.Join('\n', lines) + "\n");
        File.SetLastWriteTimeUtc(path, FixtureLastWrite);
        return path;
    }

    private static string Count(string timestamp, long total, long last) =>
        JsonSerializer.Serialize(new
        {
            timestamp,
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new
                {
                    total_token_usage = new { total_tokens = total },
                    last_token_usage = new { total_tokens = last }
                }
            }
        });

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
