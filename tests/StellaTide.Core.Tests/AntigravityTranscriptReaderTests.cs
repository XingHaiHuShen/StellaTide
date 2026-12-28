using System.Text.Json;
using System.Threading.Channels;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Antigravity;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

public sealed class AntigravityTranscriptReaderTests : IDisposable
{
    private static readonly DateOnly Day = new(2026, 12, 9);
    private static readonly DateTime Written = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
    private const string First = "de5be9e1-51d1-4f01-87fd-f5210ea189ff";
    private const string Second = "de5be9e1-51d1-4f01-87fd-f5210ea18aff";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("stellatide-agy-transcripts-");
    private string Home => OperatingSystem.IsMacOS() && (_root.FullName.StartsWith("/var/", StringComparison.Ordinal) ||
        _root.FullName.StartsWith("/tmp/", StringComparison.Ordinal)) ? "/private" + _root.FullName : _root.FullName;
    private string Brain => Path.Combine(Home, ".gemini", "antigravity", "brain");
    private readonly List<string> _opened = [];
    private long _revision;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;

    private AntigravityTranscriptReader Reader(Action? onOpen = null) =>
        new(Home, path =>
        {
            _opened.Add(path);
            onOpen?.Invoke();
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }, _ => new(1, 2, 3, _revision), timeZone: () => _zone);

    private static UsageAnalysisSnapshot Analyze(AntigravityTranscriptReader reader, DateOnly firstDay,
        DateOnly lastDay, CancellationToken token = default) =>
        reader.ReadUsage(firstDay, lastDay, includeActivity: false, includeAnalysis: true, token).Analysis!;

    private sealed class DesktopClock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => new(Written);
    }

    [Fact]
    public async Task OneTranscriptFeedsBothPresentationsAndAManualRefreshPicksUpOnlyTheAppend()
    {
        const QuotaSource source = QuotaSource.Antigravity;
        var line = JsonSerializer.Serialize(new
        {
            step_index = 7, source = "MODEL", type = "PLANNER_RESPONSE", status = "DONE",
            created_at = "2026-12-09T01:00:00Z", model = "gemini-4-carbon",
            input_tokens = 120, cache_read_tokens = 300, output_tokens = 80
        }) + "\n";
        var path = Write(First, Step(1, timestamp: "2026-11-11T12:00:00Z") +
            Step(2, timestamp: "2026-11-12T12:00:00Z") + line);
        var signals = Channel.CreateUnbounded<bool>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await using var feed = new LocalTokenFeed(source, () => Reader().ReadUsage,
            new DesktopClock(), () => signals.Writer.TryWrite(true));
        feed.Configure(new(true, true));
        await signals.Reader.ReadAsync(timeout.Token);
        var first = feed.Current.For(source);
        Assert.Equal(new TokenWindowMetrics(556, 500, 2), first.Activity!.WindowMetrics);
        var days = TokenActivityPresentation.Calendar(first.Activity.DailyUsage, Day, out var maximum);
        Assert.Equal(28, days.Length);
        Assert.Equal(500, maximum);
        Assert.Equal(56, days[0].Usage?.Tokens);
        Assert.Equal(1d, days[^1].Fraction);
        var today = UsageAnalysisPresentation.From(first.Analysis, UsageAnalysisRange.Today, Day, source);
        Assert.Equal(300d / 420, today.HitFraction);
        Assert.Equal("—", today.Metrics[3].Value);
        Assert.Equal(0.00214m, first.Analysis!.Days[^1].Totals.CostUsd);

        File.AppendAllText(path, line + Step(8, timestamp: "2026-12-09T02:00:00Z"));
        File.SetLastWriteTimeUtc(path, Written);
        feed.RequestRefresh();
        await signals.Reader.ReadAsync(timeout.Token);
        var second = feed.Current.For(source);
        Assert.Equal(new TokenWindowMetrics(612, 556, 2), second.Activity!.WindowMetrics);
        var month = UsageAnalysisPresentation.From(second.Analysis, UsageAnalysisRange.Last28Days, Day, source);
        Assert.Equal(380d / 520, month.HitFraction);
        Assert.Equal(1, second.Analysis!.Days.Sum(day => day.Totals.PricedSamples));
        Assert.Equal(3, second.Analysis.Days.Sum(day => day.Totals.Samples));
        Assert.Null(feed.Current.For(QuotaSource.Codex).Analysis);
        await feed.DisposeAsync();
        Assert.Null(feed.Current.Activity);
        Assert.Null(feed.Current.Analysis);
    }

    [Fact]
    public void BothModulesShareOnePassAndCanBeSwitchedIndependently()
    {
        Write(First, Step(1));
        Write(Second, Step(1) + Step(2));
        var reader = Reader();
        LocalTokenReading Read(bool activity, bool analysis) => reader.ReadUsage(Day, Day, activity, analysis, default);
        var chart = Read(true, false);
        Assert.Null(chart.Analysis);
        var daily = Assert.Single(chart.Daily);
        Assert.Equal(new DailyTokenUsage(Day, 112) { Source = TokenUsageSource.Local }, daily);
        Assert.Equal(2, _opened.Count);
        _opened.Clear();
        var both = Read(true, true);
        Assert.Equal(2, _opened.Count);
        Assert.Equal(daily, Assert.Single(both.Daily));
        var totals = Assert.Single(both.Analysis!.Days).Totals;
        Assert.Equal(112L, totals.Total);
        Assert.Equal(80L, totals.CachedInput);
        Assert.Equal(2L, totals.Samples);
        var analysis = Read(false, true);
        Assert.Empty(analysis.Daily);
        Assert.Equal(totals, Assert.Single(analysis.Analysis!.Days).Totals);
        var active = Read(true, false);
        Assert.Equal(daily, Assert.Single(active.Daily));
        Assert.Same(active, Read(true, false));
        _opened.Clear();
        var stopped = Read(false, false);
        Assert.Empty(stopped.Daily);
        Assert.Null(stopped.Analysis);
        Assert.Empty(_opened);
        Assert.NotSame(active, Read(true, false));
    }

    [Fact]
    public void ReadsOnlyTheDocumentedAppTranscriptAndReusesAnUnchangedSummary()
    {
        var reader = Reader();
        Assert.Empty(Analyze(reader, Day, Day).Days);
        Assert.Empty(_root.EnumerateFileSystemInfos());
        var valid = Write(First, Step(1));
        Write("not-a-uuid", Step(2));
        Write(Path.Combine("nested", Second), Step(3));
        Write(Second, Step(4), "antigravity-cli");
        Write(Second, Step(5), "antigravity-ide");
        File.WriteAllText(Path.Combine(Brain, First, "transcript.jsonl"), Step(6));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(valid)!, "settings.json"), Step(7));
        var before = Directory.GetFiles(Home, "*", SearchOption.AllDirectories).Order().ToArray();

        var result = Analyze(reader, Day, Day);
        Assert.Equal(QuotaSource.Antigravity, result.Source);
        Assert.Equal(UsageAnalysisScope.Local, result.Scope);
        Assert.Equal(Day, result.ThroughDate);
        Assert.False(result.IsPartial);
        var totals = Assert.Single(result.Days).Totals;
        Assert.Equal(56L, totals.Total);
        Assert.Equal(50L, totals.Input);
        Assert.Equal(40L, totals.CachedInput);
        Assert.Equal(6L, totals.Output);
        Assert.Equal(valid, Assert.Single(_opened));
        Assert.Same(result, Analyze(reader, Day, Day));
        Assert.Equal(before, Directory.GetFiles(Home, "*", SearchOption.AllDirectories).Order());
        reader.Clear();
        Assert.NotSame(result, Analyze(reader, Day, Day));
    }

    [Fact]
    public void SplitRowsAppendOnceAndOldOrDeletedTranscriptsStopContributing()
    {
        var reader = Reader();
        var second = Step(2);
        var path = Write(First, Step(1) + second[..54]);
        var first = Analyze(reader, Day, Day);
        Assert.True(first.IsPartial);
        Assert.Equal(56L, Assert.Single(first.Days).Totals.Total);
        File.AppendAllText(path, second[54..] + second);
        File.SetLastWriteTimeUtc(path, Written);
        var appended = Analyze(reader, Day, Day);
        Assert.False(appended.IsPartial);
        Assert.Equal(112L, Assert.Single(appended.Days).Totals.Total);
        Assert.Same(appended, Analyze(reader, Day, Day));
        File.Delete(path);
        Assert.Empty(Analyze(reader, Day, Day).Days);

        Write(First, Step(3));
        Assert.Equal(56L, Assert.Single(Analyze(reader, Day, Day).Days).Totals.Total);
        Directory.Move(Path.Combine(Brain, First), Path.Combine(Home, "moved"));
        Assert.Empty(Analyze(reader, Day, Day).Days);
    }

    [Fact]
    public void ReplacementsTruncationsAndChangedPrefixesNeverRetainTheOldIndex()
    {
        var reader = Reader();
        long? Total() => Assert.Single(Analyze(reader, Day, Day).Days).Totals.Total;
        Write(First, Step(1));
        Assert.Equal(56L, Total());
        Write(First, Step(1, 20));
        _revision++;
        Assert.Equal(66L, Total());
        Write(First, Step(1, 30) + Step(2, 30));
        Assert.Equal(152L, Total());
        Write(First, Step(3, 40));
        Assert.Equal(86L, Total());
    }

    [Fact]
    public void AnUnreadableOrChangingTranscriptCannotHideVerifiedStepsFromAnotherConversation()
    {
        var unstable = Write(First, Step(1));
        Write(Second, Step(2));
        var denied = false;
        var revision = 0L;
        var reader = new AntigravityTranscriptReader(Home,
            path => denied && path == unstable ? throw new UnauthorizedAccessException() : File.OpenRead(path),
            stream => stream.Name == unstable ? new(1, 2, 0, Math.Min(++revision, 2)) : new(1, 3, 0, 1),
            timeZone: () => TimeZoneInfo.Utc);
        // The first file changes during its first read. Its mixed result is discarded.
        var first = Analyze(reader, Day, Day);
        Assert.True(first.IsPartial);
        Assert.Equal(56L, Assert.Single(first.Days).Totals.Total);
        var stable = Analyze(reader, Day, Day);
        Assert.False(stable.IsPartial);
        Assert.Equal(112L, Assert.Single(stable.Days).Totals.Total);
        denied = true;
        var restricted = Analyze(reader, Day, Day);
        Assert.True(restricted.IsPartial);
        Assert.Equal(56L, Assert.Single(restricted.Days).Totals.Total);
        denied = false;
        Assert.Equal(112L, Assert.Single(Analyze(reader, Day, Day).Days).Totals.Total);
    }

    [Fact]
    public void OldTimestampsNeedObservedGrowthAndCountsFollowTheEventDay()
    {
        var denied = false;
        var reader = Reader(() =>
        {
            if (denied) throw new UnauthorizedAccessException();
        });
        var old = Written.AddDays(-60);
        var path = Write(First, Step(1, timestamp: "2026-09-01T12:00:00Z"));
        File.SetLastWriteTimeUtc(path, old);
        Assert.Empty(Analyze(reader, Day, Day).Days);
        Assert.Empty(_opened);
        File.AppendAllText(path, Step(2));
        File.SetLastWriteTimeUtc(path, old);
        Assert.Equal(56L, Assert.Single(Analyze(reader, Day, Day).Days).Totals.Total);
        Assert.Single(_opened);
        denied = true;
        var blocked = Analyze(reader, Day, Day);
        Assert.Empty(blocked.Days);
        Assert.True(blocked.IsPartial);
        denied = false;
        var recovered = Analyze(reader, Day, Day);
        Assert.False(recovered.IsPartial);
        Assert.Equal(56L, Assert.Single(recovered.Days).Totals.Total);
        Assert.Equal(56L, Assert.Single(reader.ReadUsage(Day, Day, true, false, default).Daily).Tokens);
        Assert.Equal(56L, Assert.Single(Analyze(reader, Day, Day).Days).Totals.Total);
        _zone = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
        Assert.Equal(56L, Assert.Single(Analyze(reader, Day, Day).Days).Totals.Total);
        Assert.Equal(56L, Assert.Single(Analyze(reader, Day.AddDays(-1), Day).Days).Totals.Total);
        Assert.Empty(Analyze(reader, Day.AddDays(1), Day.AddDays(1)).Days);
    }

    [Fact]
    public void AFileWithoutReadAccessOverridesAnOtherwiseDatedGapUntilItRecovers()
    {
        var yesterday = Day.AddDays(-1);
        var incomplete = Step(1, timestamp: "2026-12-08T01:00:00Z")
            .Replace("\"input_tokens\":10", "\"input_tokens\":null", StringComparison.Ordinal);
        Write(First, incomplete + Step(2));
        var other = Write(Second, Step(3));
        var denied = false;
        var reader = new AntigravityTranscriptReader(Home,
            path => denied && path == other ? throw new UnauthorizedAccessException() : File.OpenRead(path),
            _ => new(1, 2, 0, 1), timeZone: () => TimeZoneInfo.Utc);
        var dated = Analyze(reader, yesterday, Day);
        Assert.True(dated.IsPartial);
        Assert.Equal(yesterday, dated.MissingThrough);
        denied = true;
        var unverified = Analyze(reader, yesterday, Day);
        Assert.True(unverified.IsPartial);
        Assert.Null(unverified.MissingThrough);
        denied = false;
        Assert.Equal(yesterday, Analyze(reader, yesterday, Day).MissingThrough);
        Assert.False(Analyze(reader, Day, Day).IsPartial);
    }

    [Fact]
    public void TimeZoneAndWindowChangesRebuildOrPruneLocalCalendarDates()
    {
        Write(First, Step(1, timestamp: "2026-12-08T16:00:00Z") + Step(2) +
            Step(3, timestamp: "2026-11-11T01:00:00Z"));
        var reader = Reader();
        Assert.Single(Analyze(reader, Day, Day).Days);
        var past = Analyze(reader, Day.AddDays(-60), Day);
        Assert.Equal([Day.AddDays(-1), Day], past.Days.Select(day => day.Date));
        var chart = reader.ReadUsage(Day.AddDays(-60), Day, true, false, default);
        Assert.Equal([Day.AddDays(-1), Day], chart.Daily.Select(day => day.Date));
        Assert.All(chart.Daily, day => Assert.Equal(TokenUsageSource.Local, day.Source));
        _zone = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
        var migrated = Assert.Single(Analyze(reader, Day.AddDays(-1), Day).Days);
        Assert.Equal(Day, migrated.Date);
        Assert.Equal(112L, migrated.Totals.Total);
        Assert.Empty(Analyze(reader, Day.AddDays(1), Day.AddDays(1)).Days);
    }

    [Fact]
    public void CancellationDrainsTheHandleAndTheNextReadCanRecover()
    {
        var path = Write(First, Step(1));
        using var stopping = new CancellationTokenSource();
        var reader = Reader(stopping.Cancel);
        Assert.Throws<OperationCanceledException>(() => Analyze(reader, Day, Day, new(true)));
        Assert.Empty(_opened);
        Assert.Throws<OperationCanceledException>(() => Analyze(reader, Day, Day, stopping.Token));
        using (var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.True(exclusive.CanWrite);
        Assert.Equal(56L, Assert.Single(Analyze(reader, Day, Day).Days).Totals.Total);
    }

    [Fact]
    public void EachPassChecksBoundedFilesWithoutStarvingTheNextConversation()
    {
        const int limit = AntigravityTranscriptReader.FilesPerScan;
        for (var i = 1; i <= limit + 1; i++) Write(Guid.NewGuid().ToString("D"), Step(i));
        var reader = Reader();
        var first = Analyze(reader, Day, Day);
        Assert.True(first.IsPartial);
        Assert.Equal(limit, _opened.Count);
        Assert.Equal(56L * limit, Assert.Single(first.Days).Totals.Total);
        var second = Analyze(reader, Day, Day);
        Assert.False(second.IsPartial);
        Assert.Equal(56L * (limit + 1), Assert.Single(second.Days).Totals.Total);
    }

    [Fact]
    public void AFileLargerThanOnePassResumesWithoutReplayingAlreadyCountedSteps()
    {
        var path = Write(First, Step(1));
        using (var writer = File.AppendText(path))
        {
            var line = new string(' ', AntigravityTranscriptIndex.ReadBufferSize - 1) + "\n";
            for (var i = 0; i < AntigravityTranscriptIndex.RolloutByteLimit / line.Length; i++) writer.Write(line);
            writer.Write(Step(2));
        }
        File.SetLastWriteTimeUtc(path, Written);
        using var stopping = new CancellationTokenSource();
        var cancelOnOpen = false;
        var reader = Reader(() =>
        {
            if (cancelOnOpen) stopping.Cancel();
        });
        LocalTokenReading Read(bool details) => reader.ReadUsage(Day, Day, true, details, default);
        Assert.Equal(56L, Assert.Single(Read(false).Daily).Tokens);
        Assert.Equal(112L, Assert.Single(Read(false).Daily).Tokens);
        var first = Read(true);
        Assert.True(first.Analysis!.IsPartial);
        Assert.Null(first.Analysis.MissingThrough);
        Assert.Equal(56L, Assert.Single(first.Analysis.Days).Totals.Total);
        Assert.Equal(112L, Assert.Single(first.Daily).Tokens);
        var second = Read(true);
        Assert.False(second.Analysis!.IsPartial);
        Assert.Equal(112L, Assert.Single(second.Analysis.Days).Totals.Total);
        Assert.Equal(112L, Assert.Single(second.Daily).Tokens);
        Assert.Equal(112L, Assert.Single(Read(false).Daily).Tokens);
        Assert.True(Read(true).Analysis!.IsPartial);
        Assert.Equal(112L, Assert.Single(Read(false).Daily).Tokens);
        cancelOnOpen = true;
        Assert.Throws<OperationCanceledException>(() => reader.ReadUsage(Day, Day, true, true, stopping.Token));
        cancelOnOpen = false;
        Assert.Equal(112L, Assert.Single(Read(false).Daily).Tokens);
        reader.ReadUsage(Day, Day, false, false, default);
        Assert.Equal(56L, Assert.Single(Read(false).Daily).Tokens);
    }

    private string Write(string id, string text, string app = "antigravity")
    {
        var path = Path.Combine(Home, ".gemini", app, "brain", id, ".system_generated", "logs", "transcript.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, Written);
        return path;
    }

    private static string Step(int number, int input = 10, string timestamp = "2026-12-09T00:00:00Z") =>
        JsonSerializer.Serialize(new
        {
            step_index = number, source = "MODEL", type = "PLANNER_RESPONSE", status = "DONE",
            created_at = timestamp, model = "gemini-4-hydrogen-tiered-high",
            input_tokens = input, cache_read_tokens = 40, output_tokens = 6
        }) + "\n";

    public void Dispose() => _root.Delete(recursive: true);
}
