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

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AppendsReuseOnlyUnchangedSummariesAndMatchAFullScan(bool activity, bool analysis)
    {
        const string tool = "{\"source\":\"TOOL\",\"type\":\"TOOL_RESULT\"}\n";
        var path = Write(First, Step(1) + Step(2) + Step(3));
        Write(Second, Step(1));
        var reader = Reader();
        LocalTokenReading Read(AntigravityTranscriptReader source) =>
            source.ReadUsage(Day, Day, activity, analysis, default);
        LocalTokenReading Append(string text)
        {
            File.AppendAllText(path, text);
            File.SetLastWriteTimeUtc(path, Written);
            var result = Read(reader);
            var cold = Read(Reader());
            Assert.Equal(cold.Daily, result.Daily);
            if (analysis) Assert.True(cold.Analysis!.HasSameData(result.Analysis));
            else Assert.Null(result.Analysis);
            return result;
        }

        var initial = Read(reader);
        Assert.Same(initial, Append(tool));
        Assert.Same(initial, Append(Step(2)));
        var split = Append(tool[..8]);
        if (analysis) Assert.True(split.Analysis!.IsPartial);
        var complete = Append(tool[8..]);
        if (analysis) Assert.False(complete.Analysis!.IsPartial);
        var added = Append(Step(4));
        Assert.NotSame(complete, added);
        var dated = Append(Step(-1));
        if (analysis) Assert.Equal(Day, dated.Analysis!.MissingThrough);
        Append(Step(2, 20));
        // A second conflict changes the counts without changing the latest gap date.
        var conflict = Append(Step(3, 20));
        if (activity) Assert.Equal(112, Assert.Single(conflict.Daily).Tokens);
        if (analysis) Assert.Equal(Day, conflict.Analysis!.MissingThrough);
        Assert.Same(conflict, Append(tool));
        var undated = Append(Step(5, timestamp: "unknown"));
        if (analysis) Assert.Null(undated.Analysis!.MissingThrough);
        Write(First, Step(6, 20) + new string(' ', 4096) + "\n");
        var rewritten = Append(tool);
        if (activity) Assert.Equal(122, Assert.Single(rewritten.Daily).Tokens);
        if (analysis) Assert.False(rewritten.Analysis!.IsPartial);
    }

    [Theory]
    [InlineData(5 * 1024)]
    [InlineData(16 * 1024)]
    public void GrowthChecksTheEntireOldSmallPrefixEvenWhenCrossingTheLimit(int length)
    {
        var row = Step(1);
        var before = new string(' ', 1024) + "\n";
        var path = Write(First, before + row + new string(' ', length - before.Length - row.Length - 1) + "\n");
        var reader = Reader();
        LocalTokenReading Read(AntigravityTranscriptReader source) => source.ReadUsage(Day, Day, true, true, default);
        Assert.Equal(56, Assert.Single(Read(reader).Daily).Tokens);

        // A same-width correction falls between the three large-log samples.
        using (var stream = File.OpenWrite(path))
        {
            stream.Position = before.Length;
            stream.Write(System.Text.Encoding.UTF8.GetBytes(Step(1, 20)));
            stream.Position = stream.Length;
            stream.Write(System.Text.Encoding.UTF8.GetBytes(Step(2)));
        }
        _revision++;
        var actual = Read(reader);
        Assert.Equal(122, Assert.Single(actual.Daily).Tokens);
        Assert.True(Read(Reader()).Analysis!.HasSameData(actual.Analysis));
        Assert.Same(actual, Read(reader));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public void AnalysisRebuildKeepsOnlyAVerifiedChartPrefixAcrossAppends(bool rewrite, int appendAtInspection)
    {
        // The line budget gives three passes without a large file.
        var padding = new string('\n', 65_536);
        var path = Write(First, Step(1) + padding + Step(2) + Step(3));
        var countdown = 0;
        var reader = new AntigravityTranscriptReader(Home,
            name => new FileStream(name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete),
            _ =>
            {
                if (--countdown == 0) Append();
                return new(1, 2, 3, _revision);
            }, timeZone: () => _zone);
        void Append()
        {
            if (rewrite) Write(First, Step(1) + padding + Step(2) + Step(3, 20));
            File.AppendAllText(path, Step(4));
            File.SetLastWriteTimeUtc(path, Written);
            _revision++;
        }
        LocalTokenReading Read(bool analysis) => reader.ReadUsage(Day, Day, true, analysis, default);
        Read(false);
        Read(false);
        Assert.Equal(168, Assert.Single(Read(false).Daily).Tokens);
        var first = Read(true);
        Assert.Equal(168, Assert.Single(first.Daily).Tokens);
        Assert.True(first.Analysis!.IsPartial);

        // Before enumeration, at the initial handle check, or at the final one.
        countdown = appendAtInspection;
        if (countdown == 0) Append();
        var second = Read(true);
        Assert.Equal(rewrite ? 56 : 168, Assert.Single(second.Daily).Tokens);
        Assert.True(second.Analysis!.IsPartial);
        var last = Read(true);
        Assert.Equal(rewrite ? 234 : 224, Assert.Single(last.Daily).Tokens);
        Assert.False(last.Analysis!.IsPartial);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(10, false)]
    [InlineData(20, true)]
    public void AnalysisRebuildCannotReviveAConflictOrHideAValidStepInAnotherFile(int? otherInput, bool badWrites)
    {
        var first = Step(1);
        if (badWrites) first = first.Replace("}", ",\"cache_write_tokens\":-1}", StringComparison.Ordinal);
        Write(First, first + new string('\n', 65_536) + Step(1, 20) + Step(2));
        var reader = Reader();
        LocalTokenReading Read(bool analysis) => reader.ReadUsage(Day, Day, true, analysis, default);
        Read(false);
        Read(false);
        Assert.Equal(56, Assert.Single(Read(false).Daily).Tokens);

        // Only the first file has a checkpoint. A new file can use the same step number and time.
        if (otherInput is { } input) Write(Second, Step(1, input));
        var other = otherInput + 46 ?? 0;
        for (var pass = 1; pass <= 3; pass++)
        {
            var reading = Read(true);
            Assert.Equal(56 + other, Assert.Single(reading.Daily).Tokens);
            Assert.True(reading.Analysis!.IsPartial);
            Assert.Equal(pass < 3 ? null : Day, reading.Analysis.MissingThrough);
            Assert.Equal((pass < 3 ? 0 : 56) + other, reading.Analysis.Days.Sum(day => day.Totals.Total));
        }
    }

    [Fact]
    public void AChangedStampDuringAnIrrelevantAppendInvalidatesTheReusableSummary()
    {
        var path = Write(First, Step(1));
        var inspections = 0;
        var reader = new AntigravityTranscriptReader(Home, File.OpenRead,
            _ => new(1, 2, 0, ++inspections < 4 ? 1 : 2), timeZone: () => TimeZoneInfo.Utc);
        var initial = Analyze(reader, Day, Day);
        Assert.Equal(56, Assert.Single(initial.Days).Totals.Total);
        File.AppendAllText(path, "{\"source\":\"TOOL\"}\n");
        var changed = Analyze(reader, Day, Day);
        Assert.True(changed.IsPartial);
        Assert.Empty(changed.Days);
        Assert.True(initial.HasSameData(Analyze(reader, Day, Day)));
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
    public void TruncationBeforeOpenInvalidatesAnIndexEvenIfTheWriterRegrowsTheFile()
    {
        // The changed step sits between sample regions. The observed shorter
        // length is conclusive even when all three prefix samples still match.
        var start = new string(' ', 1024) + "\n";
        var end = new string(' ', 4096) + "\n";
        Write(First, start + Step(1) + end);
        var regrow = false;
        var reader = Reader(() =>
        {
            if (!regrow) return;
            regrow = false;
            Write(First, start + Step(1, 20) + end + Step(2));
            _revision++;
        });
        Assert.Equal(56, Assert.Single(Analyze(reader, Day, Day).Days).Totals.Total);
        Write(First, start);
        regrow = true;
        var result = Analyze(reader, Day, Day);
        Assert.Equal(122, Assert.Single(result.Days).Totals.Total);
        Assert.True(result.HasSameData(Analyze(Reader(), Day, Day)));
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
    public void AZoneChangeDuringRebuildReassignsForkCopiesAndBothOccurrencesOfTheRepeatedHour()
    {
        var day = new DateOnly(2026, 11, 1);
        _zone = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows()
            ? "Eastern Standard Time" : "America/New_York");
        var previous = Step(1, timestamp: "2026-11-01T03:59:59Z");
        var first = Step(2, timestamp: "2026-11-01T05:30:00Z");
        var second = Step(2, timestamp: "2026-11-01T06:30:00Z");
        var shared = Step(3, timestamp: "2026-11-01T08:00:00Z");
        Write(First, previous + first + new string('\n', 32_768) + shared);
        Write(Second, previous + second + shared);
        var reader = Reader();
        LocalTokenReading Read(bool details) => reader.ReadUsage(day.AddDays(-1), day, true, details, default);
        Read(false);
        var chart = Read(false);
        Assert.Equal([56L, 168L], chart.Daily.Select(d => d.Tokens));
        var mixed = Read(true);
        Assert.True(mixed.Analysis!.IsPartial);
        Assert.Equal(chart.Daily, mixed.Daily);

        _zone = TimeZoneInfo.Utc;
        Read(true);
        var rebuilt = Read(true);
        Assert.False(rebuilt.Analysis!.IsPartial);
        Assert.Equal(4L, Assert.Single(rebuilt.Analysis.Days).Totals.Samples);
        var current = Assert.Single(rebuilt.Daily);
        Assert.Equal(day, current.Date);
        Assert.Equal(224L, current.Tokens);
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
    public void PrefixChecksAndReadAheadShareBothByteBudgets()
    {
        const int limit = AntigravityTranscriptIndex.RolloutByteLimit;
        const int count = AntigravityTranscriptIndex.ScanByteLimit / limit + 1;
        for (var i = 1; i <= count; i++)
        {
            var path = Write(Guid.NewGuid().ToString("D"), Step(i));
            using (var file = File.OpenWrite(path))
            {
                file.Position = limit;
                file.Write(System.Text.Encoding.UTF8.GetBytes("\n" + Step(count + i)));
            }
            File.SetLastWriteTimeUtc(path, Written);
        }
        var bytes = new Dictionary<string, int>();
        var reader = new AntigravityTranscriptReader(Home,
            path => new CountingFile(path, length => bytes[path] = bytes.GetValueOrDefault(path) + length),
            _ => new(1, 2, 3, 1), timeZone: () => _zone);
        long total = 0;
        for (var pass = 0; pass < 3; pass++)
        {
            bytes.Clear();
            var result = reader.ReadUsage(Day, Day, true, false, default);
            total = Assert.Single(result.Daily).Tokens;
            Assert.All(bytes.Values, used => Assert.InRange(used, 0, limit));
            Assert.InRange(bytes.Values.Sum(), 0, AntigravityTranscriptIndex.ScanByteLimit);
        }
        Assert.Equal(2 * count * 56L, total);
        bytes.Clear();
        reader.ReadUsage(Day, Day, true, false, default);
        Assert.Empty(bytes);
    }

    private sealed class CountingFile(string path, Action<int> record) : FileStream(path,
        FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
    {
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var count = RandomAccess.Read(SafeFileHandle, buffer, Position);
            Position += count;
            if (count > 0) record(count);
            return count;
        }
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
        _opened.Clear();
        var second = Analyze(reader, Day, Day);
        Assert.False(second.IsPartial);
        Assert.Equal(limit, _opened.Count);
        Assert.Distinct(_opened);
        Assert.Equal(56L * (limit + 1), Assert.Single(second.Days).Totals.Total);
    }

    [Fact]
    public void RecentAppendsStayVisibleWhileExpiredTranscriptsStillGetTheirTurn()
    {
        var active = Write(First, Step(1));
        var reader = Reader();
        LocalTokenReading Read() => reader.ReadUsage(Day, Day, true, true, default);
        Assert.Equal(56L, Assert.Single(Read().Daily).Tokens);

        var old = Written.AddDays(-60);
        var expired = Step(99, timestamp: "2026-10-10T00:00:00Z");
        var other = Write(Second, expired);
        File.SetLastWriteTimeUtc(other, old);
        const int limit = AntigravityTranscriptReader.FilesPerScan;
        for (var i = 0; i < 2 * limit; i++)
            File.SetLastWriteTimeUtc(Write(Guid.NewGuid().ToString("D"), expired), old);

        // The new folders alone need three passes. The old timestamps stay fixed
        // even as both writers append, so the reader must still check length.
        for (var i = 1; i <= 3; i++)
        {
            File.AppendAllText(active, Step(i + 1));
            File.SetLastWriteTimeUtc(active, Written);
            var reading = Read();
            Assert.Equal(56L * (i + 1), Assert.Single(reading.Daily).Tokens);
            Assert.Equal(i < 3, reading.Analysis!.IsPartial);
        }
        Assert.DoesNotContain(other, _opened);

        File.AppendAllText(other, Step(5));
        File.SetLastWriteTimeUtc(other, old);
        for (var i = 0; i < 3; i++) Read();
        Assert.Contains(other, _opened);
        File.AppendAllText(other, Step(6));
        File.SetLastWriteTimeUtc(other, old);
        var resumed = Read();
        Assert.Equal(336L, Assert.Single(resumed.Daily).Tokens);
        Assert.Equal(336L, Assert.Single(resumed.Analysis!.Days).Totals.Total);
        Assert.False(resumed.Analysis.IsPartial);
    }

    [Fact]
    public void GrowthOutranksNewerIdleFilesForOnePassAndOtherWritersStillGetATurn()
    {
        var idle = Write(First, Step(1));
        Write(Second, Step(2));
        File.SetLastWriteTimeUtc(idle, Written.AddHours(1));
        var writers = Enumerable.Range(0, 3).Select(i => Write(Guid.NewGuid().ToString("D"), Step(i + 3))).ToArray();
        var stale = Written.AddHours(-6);
        foreach (var path in writers) File.SetLastWriteTimeUtc(path, stale);
        var reader = Reader();
        LocalTokenReading Read()
        {
            _opened.Clear();
            return reader.ReadUsage(Day, Day, true, true, default);
        }
        void Append(int start)
        {
            for (var i = 0; i < writers.Length; i++)
            {
                File.AppendAllText(writers[i], Step(start + i));
                File.SetLastWriteTimeUtc(writers[i], stale);
            }
        }

        Read();
        Append(6);
        Assert.Equal(8 * 56L, Assert.Single(Read().Daily).Tokens);
        for (var i = 0; i < AntigravityTranscriptReader.FilesPerScan; i++)
            File.SetLastWriteTimeUtc(Write(Guid.NewGuid().ToString("D"), string.Empty), Written.AddDays(-60));

        Append(9);
        Assert.Equal(10 * 56L, Assert.Single(Read().Daily).Tokens);
        Assert.Equal(2, _opened.Count);
        Assert.All(_opened, path => Assert.Contains(path, writers));
        Append(12);
        var caughtUp = Read();
        Assert.Equal(14 * 56L, Assert.Single(caughtUp.Daily).Tokens);
        Assert.Equal(14L, Assert.Single(caughtUp.Analysis!.Days).Totals.Samples);
        Assert.False(caughtUp.Analysis.IsPartial);

        Read();
        Read();
        Assert.Equal(idle, _opened[0]);
    }

    [Fact]
    public void ARecentTranscriptIsRevalidatedAfterCancellationAndAChangeOfTimeZone()
    {
        var yesterday = Day.AddDays(-1);
        var active = Write(First, Step(1, timestamp: "2026-12-08T20:00:00Z"));
        using var stopping = new CancellationTokenSource();
        var cancel = false;
        var reader = Reader(() =>
        {
            if (cancel) stopping.Cancel();
        });
        Assert.Equal(yesterday, Assert.Single(Analyze(reader, yesterday, Day).Days).Date);
        for (var i = 0; i < AntigravityTranscriptReader.FilesPerScan; i++)
            Write(Guid.NewGuid().ToString("D"), string.Empty);
        File.AppendAllText(active, Step(2));
        File.SetLastWriteTimeUtc(active, Written);
        _opened.Clear();
        cancel = true;
        Assert.Throws<OperationCanceledException>(() => Analyze(reader, yesterday, Day, stopping.Token));
        Assert.Equal(active, Assert.Single(_opened));

        cancel = false;
        _zone = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
        var resumed = Analyze(reader, yesterday, Day);
        Assert.True(resumed.IsPartial);
        var local = Assert.Single(resumed.Days);
        Assert.Equal(Day, local.Date);
        Assert.Equal(112L, local.Totals.Total);
        Assert.False(Analyze(reader, yesterday, Day).IsPartial);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileLargerThanOnePassResumesWithoutReplayingAlreadyCountedSteps(bool appendBeforeCancellation)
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
        // The next analysis rebuild sees a newer revision before cancellation.
        // Reverting to chart-only should append to the older verified checkpoint.
        if (appendBeforeCancellation)
        {
            File.AppendAllText(path, Step(3));
            _revision++;
        }
        cancelOnOpen = true;
        Assert.Throws<OperationCanceledException>(() => reader.ReadUsage(Day, Day, true, true, stopping.Token));
        cancelOnOpen = false;
        Assert.Equal(appendBeforeCancellation ? 168L : 112L, Assert.Single(Read(false).Daily).Tokens);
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
