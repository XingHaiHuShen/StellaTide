using System.IO;
using System.Text;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Tests;

// Run the same log transitions through each host's file checks and scan budget.
public abstract class LocalTokenReadingScenarios
{
    private static readonly DateOnly Day = new(2026, 12, 9);
    private const int OldTail = 2 * LocalTokenIndex.RolloutByteLimit;
    private protected abstract string Home { get; }
    private protected abstract ReadLocalTokens OpenReader(TimeZoneInfo zone, Action? onOpen = null);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RebuildingAnalysisKeepsOnlyAVerifiedChartUntilItCatchesUp(bool changeOldTail, bool switchBack)
    {
        var read = OpenReader(TimeZoneInfo.Utc);
        LocalTokenReading Read(bool analysis) => read(Day.AddDays(-1), Day, true, analysis, default);

        var path = LoadCompleteChart(read);
        Assert.Equal(30L, Assert.Single(Read(true).Daily).Tokens);
        Append(path, changeOldTail);
        AssertReading(Read(true), changeOldTail ? 10L : 30L, analysis: 10, partial: true);
        var total = changeOldTail ? 30L : 40L;
        AssertReading(Read(!switchBack), total, switchBack ? null : total);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SwitchingAnalysisDuringAnAppendRechecksTheOriginalTail(bool analysisWasOn, bool changeOldTail)
    {
        using var stop = new CancellationTokenSource();
        var cancelOnOpen = false;
        var read = OpenReader(TimeZoneInfo.Utc, () => { if (cancelOnOpen) stop.Cancel(); });
        LocalTokenReading Read(bool analysis) => read(Day.AddDays(-1), Day, true, analysis, default);
        var path = LoadCompleteChart(read);
        if (analysisWasOn) Assert.Equal(30L, Assert.Single(Read(true).Daily).Tokens);
        Append(path, changeOldTail);
        cancelOnOpen = true;
        Assert.Throws<OperationCanceledException>(() => read(Day.AddDays(-1), Day, true, analysisWasOn, stop.Token));
        cancelOnOpen = false;

        // Disabling analysis can resume directly at a verified chart boundary.
        // Enabling it requires reading the earlier detail records from byte zero.
        var partialPasses = analysisWasOn && !changeOldTail ? 0 : 2;
        for (var pass = 0; pass < partialPasses; pass++)
            AssertReading(Read(!analysisWasOn), changeOldTail ? 10L : 30L, analysisWasOn ? null : 10, partial: true);

        var total = changeOldTail ? 30L : 40L;
        AssertReading(Read(!analysisWasOn), total, analysisWasOn ? null : total);
    }

    private static void AssertReading(LocalTokenReading result, long chart, long? analysis, bool partial = false)
    {
        Assert.Equal(chart, Assert.Single(result.Daily).Tokens);
        if (analysis is null) Assert.Null(result.Analysis);
        else
        {
            Assert.Equal(partial, result.Analysis!.IsPartial);
            Assert.Equal(analysis, Assert.Single(result.Analysis.Days).Totals.Total);
        }
    }

    [Fact]
    public void MovingAndTruncatingALogReplacesItsCountsOnTheCorrectLocalDay()
    {
        var path = NewLog();
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(8), "Test", "Test");
        var read = OpenReader(zone);
        DailyTokenUsage Total() => Assert.Single(read(Day.AddDays(-1), Day, true, false, default).Daily);
        Assert.Equal(new DailyTokenUsage(Day, 10), Total());
        var archived = Directory.CreateDirectory(Path.Combine(Home, "archived_sessions"));
        var moved = Path.Combine(archived.FullName, Path.GetFileName(path));
        File.Move(path, moved);
        File.AppendAllText(moved, DetailedCount(30, 20) + "\n");
        File.SetLastWriteTimeUtc(moved, Day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        Assert.Equal(new DailyTokenUsage(Day, 30), Total());
        File.WriteAllText(moved, DetailedCount(20, 20) + "\n");
        File.SetLastWriteTimeUtc(moved, Day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        Assert.Equal(new DailyTokenUsage(Day, 20), Total());
        var utc = OpenReader(TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.Zero, "Test", "Test"));
        Assert.Equal(new DailyTokenUsage(Day.AddDays(-1), 20),
            Assert.Single(utc(Day.AddDays(-1), Day, true, false, default).Daily));
    }

    private string NewLog()
    {
        var sessions = Directory.CreateDirectory(Path.Combine(Home, "sessions"));
        var path = Path.Combine(sessions.FullName, "rollout-growing.jsonl");
        File.WriteAllText(path, DetailedCount(10, 10) + "\n");
        File.SetLastWriteTimeUtc(path, Day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        return path;
    }

    private string LoadCompleteChart(ReadLocalTokens read)
    {
        var path = NewLog();
        using (var file = File.OpenWrite(path))
        {
            file.Position = OldTail - 1;
            file.WriteByte((byte)'\n');
            file.Write(Encoding.UTF8.GetBytes(DetailedCount(30, 20) + "\n"));
        }
        File.SetLastWriteTimeUtc(path, Day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        long Total() => Assert.Single(read(Day.AddDays(-1), Day, true, false, default).Daily).Tokens;
        Assert.Equal([10L, 10L, 30L], new[] { Total(), Total(), Total() });
        return path;
    }

    private static void Append(string path, bool changeOldTail)
    {
        // An edit outside the shorter detail prefix invalidates the old chart.
        if (changeOldTail)
        {
            using var file = File.OpenWrite(path);
            file.Position = OldTail;
            file.Write(Encoding.UTF8.GetBytes(DetailedCount(20, 10) + "\n"));
        }
        File.AppendAllText(path, DetailedCount(changeOldTail ? 30 : 40, 10) + "\n");
        File.SetLastWriteTimeUtc(path, Day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddMinutes(1));
    }

    private protected static string DetailedCount(long total, long last) =>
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

    private protected static object Breakdown(long count) => new
    {
        total_tokens = count, input_tokens = count * 8 / 10, cached_input_tokens = count / 2,
        cache_write_input_tokens = 0, output_tokens = count / 5, reasoning_output_tokens = 0
    };
}
