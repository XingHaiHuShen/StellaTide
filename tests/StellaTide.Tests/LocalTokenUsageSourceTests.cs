using System.IO;
using System.Text.Json;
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
