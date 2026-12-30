using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Tests;

public sealed class CodexUsageAnalysisIndexTests
{
    private static readonly DateOnly Today = new(2026, 12, 9);
    private static readonly DateOnly Yesterday = Today.AddDays(-1);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone(
        "Usage test UTC+08", TimeSpan.FromHours(8), "UTC+08", "UTC+08");
    private const string BeforeMidnight = "2026-12-08T15:59:59Z";
    private const string AfterMidnight = "2026-12-08T16:00:00Z";
    private const string Owner = "10000000-0000-4000-8000-000000000001";
    private const string Parent = "10000000-0000-4000-8000-000000000002";
    private static readonly UsageBreakdown Request = new(110, 100, 40, 60, 10, 5);

    [Fact]
    public void CountsOnlyOwnedResponsesOnTheirLocalDayEvenWhenToolsDelayTheSnapshot()
    {
        var first = Response("one", 1_110, "gpt-5.4", BeforeMidnight);
        var index = Read(Header(parent: Parent) +
            Response("inherited", 1_000, "gpt-5.5", thread: Parent) +
            first + first +
            Count(1_110) + Count(1_110) +
            Response("two", 1_220, "gpt-5.5") + Count(1_220) +
            Response("three", 1_330, model: null) + Count(1_330));

        var days = Analysis(index);
        Assert.Equal(new DailyUsageAnalysis(Yesterday, TokenSourceProfile.Codex.Analyze(Request, "gpt-5.4")), days[0]);
        Assert.Equal(new DailyUsageAnalysis(Today,
            TokenSourceProfile.Codex.Analyze(Request, "gpt-5.5").Add(TokenSourceProfile.Codex.Analyze(Request, null))), days[1]);
        Assert.Equal(1, days[1].Totals.PricedSamples);
        Assert.Equal(2, days[1].Totals.Samples);
        Assert.False(index.AnalysisIncomplete);
        Assert.Equal(new DailyTokenUsage(Today, 220),
            Assert.Single(LocalTokenIndex.Summarize([index], Yesterday, Today)));
    }

    [Theory]
    [InlineData(220, 2, false)]
    [InlineData(110, 1, true)]
    [InlineData(910, 1, true)]
    public void KeepsOnlySnapshotPrefixesEndingAtTheFirstNativeBaseline(
        long nativeTotal, long expectedSamples, bool incomplete)
    {
        var index = Read(Header() + Count(110, BeforeMidnight) +
            Response("new", nativeTotal, "gpt-5.4") + Count(nativeTotal));
        Assert.Equal(expectedSamples, Analysis(index).Sum(day => day.Totals.Samples));
        Assert.Equal(incomplete, index.AnalysisIncomplete);
        index.Prune(Today);
        Assert.False(index.AnalysisIncomplete);
        Assert.Equal(110, Assert.Single(Analysis(index)).Totals.Total);
    }

    [Fact]
    public void ReplaysAndBrokenCumulativeRecordsCannotCreateExtraRequests()
    {
        var first = Response("one", 110);
        var second = Response("two", 220);
        var index = Read(Header() + first + second + first + second +
            Response("three", 330) + Response("three", 440) +
            Response("gap", 660) + Response("four", 770) +
            Response("bad", 1) + Response("other", 880, thread: Parent));

        var totals = Assert.Single(Analysis(index)).Totals;
        Assert.True(index.AnalysisIncomplete);
        Assert.Equal(4, totals.Samples);
        Assert.Equal(440, totals.Total);
        Assert.Equal(400, totals.Input);
        Assert.Equal(160, totals.CachedInput);
        Assert.Equal(240, totals.CacheWriteInput);
        Assert.Equal(40, totals.Output);
        Assert.Equal(20, totals.ReasoningOutput);
    }

    [Fact]
    public void ANewSnapshotWithoutAResponseMarksANativeRolloutIncomplete()
    {
        var index = Read(Header() + Response("one", 110) + Count(110) + Count(220));
        Assert.True(index.AnalysisIncomplete);
        Assert.Equal(110, Assert.Single(Analysis(index)).Totals.Total);
        Assert.Equal(220, index.DailyTokens[Today]);
    }

    [Fact]
    public void ComparesDelayedSnapshotsWithCumulativeUsageInsteadOfPairingAdjacentLines()
    {
        var one = Response("one", 110);
        var missing = Read(Header() + one + Count(220));
        Assert.True(missing.AnalysisIncomplete);
        Assert.Equal(110, Assert.Single(Analysis(missing)).Totals.Total);

        var delayed = Read(Header() + one + Response("two", 220) + Count(110) + Count(220));
        Assert.False(delayed.AnalysisIncomplete);
        Assert.Equal(220, Assert.Single(Analysis(delayed)).Totals.Total);

        var previousDay = Header() + Response("old", 110, timestamp: BeforeMidnight) + Count(110, BeforeMidnight);
        using var log = Log(previousDay + Count(220));
        var recent = new LocalTokenIndex(collectAnalysis: true);
        recent.Read(log, Today, Zone, new byte[257], int.MaxValue, default);
        Assert.True(recent.AnalysisIncomplete);
        Assert.Empty(Analysis(recent));
        Assert.Equal(110, recent.DailyTokens[Today]);
    }

    [Fact]
    public void DelayedSnapshotReplayAcrossMidnightKeepsTheOriginalChartAndResponseDays()
    {
        var first = Count(110, BeforeMidnight);
        var second = Count(220);
        var prefix = Header() + Response("one", 110, timestamp: BeforeMidnight) + first +
            Response("two", 220) + second;
        var suffix = second + first + second + Response("three", 330) + Count(330);
        using var stream = Log(prefix + suffix);
        var index = new LocalTokenIndex(collectAnalysis: true);
        var buffer = new byte[127];
        index.Read(stream, Yesterday, Zone, buffer, Encoding.UTF8.GetByteCount(prefix), default);
        Assert.True(index.MatchesPrefix(stream));
        index.Read(stream, Yesterday, Zone, buffer, int.MaxValue, default);

        Assert.Equal([new DailyTokenUsage(Yesterday, 110), new DailyTokenUsage(Today, 220)],
            LocalTokenIndex.Summarize([index], Yesterday, Today));
        Assert.Equal([110L, 220L], Analysis(index).Select(day => day.Totals.Total));
        Assert.Equal(3L, Analysis(index).Sum(day => day.Totals.Samples));
        Assert.False(index.AnalysisIncomplete);
    }

    [Fact]
    public void IdenticalTimesCannotDistinguishAnOldCounterFromAReset()
    {
        var index = Read(Header() + Response("one", 110) + Count(110) + Response("two", 220) +
            Count(220) + Count(110) + Count(220) + Response("three", 330) + Count(330));
        Assert.True(index.AnalysisIncomplete);
        Assert.Equal(330L, Assert.Single(Analysis(index)).Totals.Total);
    }

    [Fact]
    public void ARealSnapshotResetWithNewTimesStillCountsSubsequentIncrements()
    {
        var index = Read(Count(110, BeforeMidnight) + Count(220) +
            Count(110, "2026-12-08T16:00:01Z") + Count(220, "2026-12-08T16:00:02Z") +
            Count(330, "2026-12-08T16:00:03Z"));
        Assert.Equal(440L, index.DailyTokens.Values.Sum());
        Assert.Equal(440L, Analysis(index).Sum(day => day.Totals.Total));
        Assert.True(index.AnalysisIncomplete); // The reset itself is not a verified increment.
    }

    [Fact]
    public void LegacySnapshotsRejectAnOlderReplayWithoutNativeResponses()
    {
        var first = Count(110, BeforeMidnight);
        var second = Count(220);
        var index = Read(first + second + first + second + Count(330));
        Assert.Equal(330L, index.DailyTokens.Values.Sum());
        Assert.Equal(330L, Analysis(index).Sum(day => day.Totals.Total));
        Assert.False(index.AnalysisIncomplete);
        index.Reset();
        using var newLog = Log(first);
        index.Read(newLog, Yesterday, Zone, new byte[127], int.MaxValue, default);
        Assert.Equal(110L, Assert.Single(index.DailyTokens).Value);
    }

    [Fact]
    public void AReplayedResponseWithALargerCounterCannotInventANewCharge()
    {
        var index = Read(Header() + Response("one", 110) + Response("two", 220) + Response("one", 330));
        var summary = LocalTokenIndex.AnalysisSnapshot([index], Yesterday, Today, scanning: false);
        Assert.True(summary.IsPartial);
        Assert.Equal(Today, summary.MissingThrough);
        Assert.Equal(2, Assert.Single(summary.Days).Totals.Samples);
        Assert.Equal(220, Assert.Single(summary.Days).Totals.Total);
        var scanning = LocalTokenIndex.AnalysisSnapshot([index], Yesterday, Today, scanning: true);
        Assert.True(scanning.IsPartial);
        Assert.Null(scanning.MissingThrough);
    }

    [Fact]
    public void LegacyForkSkipsTheInheritedPrefixUntilItsOwnSettings()
    {
        var index = Read(Header(parent: Parent) + Context("inherited", "gpt-5.4") + Count(110) +
            Entry("event_msg", new { type = "thread_settings_applied", thread_id = Owner }) + Count(220));
        Assert.Equal(TokenSourceProfile.Codex.Analyze(Request, null), Assert.Single(Analysis(index)).Totals);
        Assert.False(index.AnalysisIncomplete);
        Assert.Equal(110, index.DailyTokens[Today]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ForksAdvanceTheSnapshotBaselineWithoutRecountingParentDays(bool analyze, bool oversized)
    {
        var parent = Read(Entry("session_meta", new { id = Parent }) + Count(110));
        var copied = Entry("session_meta", new
        {
            id = Owner, forked_from_id = Parent, base_instructions = oversized ? new string('x', 35_000) : null
        }) + Count(110);
        var owned = Entry("event_msg", new { type = "thread_settings_applied", thread_id = Owner }) + Count(220);
        using var stream = Log(copied + owned);
        var child = new LocalTokenIndex(analyze);
        var buffer = new byte[127];
        child.Read(stream, Yesterday, Zone, buffer, Encoding.UTF8.GetByteCount(copied), default);
        Assert.Empty(child.DailyTokens);
        child.Read(stream, Yesterday, Zone, buffer, int.MaxValue, default);
        Assert.Equal(110, Assert.Single(child.DailyTokens).Value);
        var chart = LocalTokenIndex.Summarize([parent, child], Yesterday, Today);
        Assert.Equal(220, Assert.Single(chart).Tokens);
        var account = new TokenActivitySummary(null, null, null, null, null, [new(Today, 0)]);
        Assert.Equal(0, Assert.Single(TokenActivitySummary.CombineDailyUsage(account, chart, Today)!.DailyUsage).Tokens);
        if (analyze)
            Assert.Equal(220, Assert.Single(LocalTokenIndex.SummarizeAnalysis([parent, child], Yesterday, Today)).Totals.Total);
        else
            Assert.Empty(Analysis(child));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DamagedResponseTimeMarksEveryRangeButDoesNotHideTheNextValidResponse(bool append)
    {
        var index = Read(Header() + Response("one", 110) + Response("two", 220, timestamp: "invalid") +
            (append ? Response("three", 330) : ""));
        var summary = LocalTokenIndex.AnalysisSnapshot([index], Yesterday, Today, scanning: false);
        Assert.True(summary.IsPartial);
        Assert.Null(summary.MissingThrough);
        var totals = Assert.Single(summary.Days).Totals;
        Assert.Equal(append ? 220 : 110, totals.Total);
        Assert.Equal(append ? 2 : 1, totals.PricedSamples);
    }

    [Fact]
    public void TheFirstOwnedNativeResponseEndsTheCopiedPrefixWithoutSettings()
    {
        var copied = Header(parent: Parent) + Response("other", 110, timestamp: "invalid", thread: Parent) + Count(110);
        var own = Response("own", 220) + Count(220);
        var index = Read(copied + own);
        Assert.False(index.AnalysisIncomplete);
        Assert.Equal(110, Assert.Single(index.DailyTokens).Value);
        Assert.Equal(110, Assert.Single(Analysis(index)).Totals.Total);
        using var stream = Log(copied + own);
        var plain = new LocalTokenIndex();
        plain.Read(stream, Yesterday, Zone, new byte[257], int.MaxValue, default);
        Assert.Equal(index.DailyTokens, plain.DailyTokens);
        Assert.Empty(Analysis(plain));
    }

    [Theory]
    [InlineData(false, 83)]
    [InlineData(true, 83)]
    [InlineData(false, LocalTokenIndex.ReadBufferSize)]
    [InlineData(true, LocalTokenIndex.ReadBufferSize)]
    public void OversizedSettingsCanEndACopiedPrefixWithoutReadingTheLargeField(bool analyze, int bufferSize)
    {
        var settings = Entry("event_msg", new
        {
            type = "thread_settings_applied", thread_id = Owner, instructions = new string('x', 35_000)
        });
        using var stream = Log(Header(parent: Parent) + Context("old", "gpt-5.4") + Count(110) + settings + Count(220));
        var index = new LocalTokenIndex(analyze);
        index.Read(stream, Yesterday, Zone, new byte[bufferSize], int.MaxValue, default);
        Assert.Equal(110, Assert.Single(index.DailyTokens).Value);
        if (analyze) Assert.Equal(TokenSourceProfile.Codex.Analyze(Request, null), Assert.Single(Analysis(index)).Totals);
        else Assert.Empty(Analysis(index));
        Assert.False(index.AnalysisIncomplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidEscapedThreadIdsCannotEndAForkPrefixOrInterruptALaterCount(bool analyze)
    {
        var broken = Owner[..^1] + @"\uD800";
        var settings = Entry("event_msg", new { type = "thread_settings_applied", thread_id = Owner });
        var invalid = settings.Replace(Owner, broken, StringComparison.Ordinal) +
            Response("broken", 110).Replace(Owner, broken, StringComparison.Ordinal) +
            Count(110).Replace("\"info\":", $"\"thread_id\":\"{broken}\",\"info\":", StringComparison.Ordinal);
        using var stream = Log(Header(parent: Parent) + invalid + settings + Count(220));
        var index = new LocalTokenIndex(analyze);
        index.Read(stream, Yesterday, Zone, new byte[83], int.MaxValue, default);
        Assert.Equal(110, Assert.Single(index.DailyTokens).Value);
        if (analyze)
        {
            Assert.True(index.AnalysisIncomplete);
            Assert.Equal(110, Assert.Single(Analysis(index)).Totals.Total);
        }
        else
            Assert.Empty(Analysis(index));
    }

    [Fact]
    public void InvalidEscapesInHeadersAndTypesDoNotInterruptRecovery()
    {
        var broken = Header().Replace(Owner, @"\uDC00", StringComparison.Ordinal);
        var noise = Count(110).Replace("event_msg", @"event_ms\uD800", StringComparison.Ordinal);
        var index = Read(broken + Header() + noise + Response("valid", 110) + Count(110));
        Assert.Equal(110, Assert.Single(index.DailyTokens).Value);
        Assert.Equal(110, Assert.Single(Analysis(index)).Totals.Total);
    }

    [Fact]
    public void InvalidSnapshotOwnershipCannotAuthorizeAnEstimate()
    {
        var broken = Count(110).Replace("\"info\":", "\"thread_id\":\"\\uD800\",\"info\":", StringComparison.Ordinal);
        var index = Read(Header() + Context("old", "gpt-5.4") + broken + Count(220));
        Assert.Equal(220, Assert.Single(index.DailyTokens).Value);
        Assert.True(index.AnalysisIncomplete);
        Assert.Equal(110, Assert.Single(Analysis(index)).Totals.Total);
    }

    [Fact]
    public void InvalidEscapesInPropertyNamesCannotSwitchTheThread()
    {
        var settings = Entry("event_msg", new { type = "thread_settings_applied", thread_id = Owner });
        var broken = settings.Replace("thread_id", @"thread_i\uD800", StringComparison.Ordinal);
        var index = Read(Header(parent: Parent) + broken + Count(110) + settings + Count(220));
        Assert.Equal(110, Assert.Single(index.DailyTokens).Value);
        Assert.Equal(110, Assert.Single(Analysis(index)).Totals.Total);
    }

    [Fact]
    public void InvalidEscapesInCompleteResponseTimesPreserveTheCumulativeBaseline()
    {
        var damaged = Response("two", 220).Replace(AfterMidnight, @"2026-12-08T15:59:59\uD800", StringComparison.Ordinal);
        var index = Read(Header() + Response("one", 110) + damaged + Response("three", 330));
        var summary = LocalTokenIndex.AnalysisSnapshot([index], Yesterday, Today, scanning: false);
        Assert.True(summary.IsPartial);
        Assert.Null(summary.MissingThrough);
        Assert.Equal(220, Assert.Single(summary.Days).Totals.Total);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("17")]
    [InlineData("false")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"2026-12-08T15:59:59\\uD800\"")]
    public void TruncatedUsageWithAnInvalidTimestampStillMarksAnUndatedGap(string timestamp)
    {
        var response = "{\"timestamp\":" + timestamp + ",\"type\":\"token_usage_record\",\"payload\":\n";
        var count = "{\"timestamp\":" + timestamp + ",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":\n";
        foreach (var damaged in new[] { response, count })
        {
            var index = Read(Header() + damaged + Response("valid", 110));
            var summary = LocalTokenIndex.AnalysisSnapshot([index], Yesterday, Today, scanning: false);
            Assert.True(summary.IsPartial);
            Assert.Null(summary.MissingThrough);
            Assert.Equal(110, Assert.Single(summary.Days).Totals.Total);
        }
    }

    [Fact]
    public void AnUnattributedNativeResponseCannotTurnItsSnapshotIntoAnAnalyzedRequest()
    {
        var unknown = Response("no-header", 110) + Count(110);
        var index = Read(unknown);
        Assert.True(index.AnalysisIncomplete);
        Assert.Empty(Analysis(index));
        Assert.Equal(110, Assert.Single(index.DailyTokens).Value);
        var malformed = Response("no-thread", 110)
            .Replace($"\"thread_id\":\"{Owner}\"", "\"thread_id\":null", StringComparison.Ordinal);
        var settings = Entry("event_msg", new { type = "thread_settings_applied", thread_id = Owner });
        var recovered = Read(Header() + malformed + Count(110) + settings + Count(220));
        Assert.True(recovered.AnalysisIncomplete);
        Assert.Equal(110, Assert.Single(Analysis(recovered)).Totals.Total);
    }

    [Fact]
    public void UnattributedLegacySnapshotsUseTheirBaselineAndKnownForeignSnapshotsDoNotCount()
    {
        var foreign = Count(110).Replace("\"info\":", $"\"thread_id\":\"{Parent}\",\"info\":", StringComparison.Ordinal);
        var index = Read(Header() + foreign + Count(220));
        Assert.Equal(110, Assert.Single(index.DailyTokens).Value);
        Assert.Equal(110, Assert.Single(Analysis(index)).Totals.Total);
        Assert.False(index.AnalysisIncomplete);
        var unverified = Read(foreign);
        Assert.Equal(110, Assert.Single(unverified.DailyTokens).Value);
        Assert.Empty(Analysis(unverified));
        index.Reset();
        using var legacy = Log(Count(110) + Count(220));
        index.Read(legacy, Yesterday, Zone, new byte[64], int.MaxValue, default);
        Assert.Equal(220, Assert.Single(index.DailyTokens).Value);
        Assert.Equal(220, Assert.Single(Analysis(index)).Totals.Total);
    }

    [Fact]
    public void DamagedSnapshotsAndTruncatedRecordsReportGapsButRateOnlyMessagesDoNot()
    {
        var rate = Entry("event_msg", new { type = "token_count", info = (object?)null });
        var noise = """{"type":"response_item","payload":{"type":"token_usage_record","content":""" + "\n";
        var unrelated = """{"type":"event_msg","metadata":{"type":"token_count"},"payload":""" + "\n";
        var ok = Read(Count(110) + rate + noise + unrelated);
        Assert.False(ok.AnalysisIncomplete);

        var unknown = Read(Count(110) + Count(220, "invalid") + Count(330));
        Assert.True(unknown.AnalysisIncomplete);
        Assert.Equal(220, Assert.Single(unknown.DailyTokens).Value);
        Assert.Equal(220, Assert.Single(Analysis(unknown)).Totals.Total);

        var damaged = """{"payload":{"type":"token_count"},"type":"event_msg","timestamp":"2026-12-08T15:59:59Z","bad":""" + "\n";
        var snapshot = LocalTokenIndex.AnalysisSnapshot([Read(damaged)], Yesterday, Today, scanning: false);
        Assert.True(snapshot.IsPartial);
        Assert.Equal(Yesterday, snapshot.MissingThrough);

        var truncated = Response("bad", 110, timestamp: BeforeMidnight)[..^8] + "\n";
        var dated = Read(Header() + truncated + Response("known", 220));
        var summary = LocalTokenIndex.AnalysisSnapshot([dated, ok], Yesterday, Today, scanning: false);
        Assert.True(summary.IsPartial);
        Assert.Equal(Yesterday, summary.MissingThrough);
        var global = LocalTokenIndex.AnalysisSnapshot([dated, unknown], Yesterday, Today, scanning: false);
        Assert.True(global.IsPartial);
        Assert.Null(global.MissingThrough);
        unknown.Reset();
        Assert.False(unknown.AnalysisIncomplete);
    }

    [Fact]
    public void SnapshotGapsApplyOnlyToTheRequestedLocalDaysAndFollowTheWindow()
    {
        var future = Today.AddDays(2);
        var index = Read(Count(110) + Count(-1, BeforeMidnight) + Count(-1, "2026-12-10T16:00:00Z"));
        UsageAnalysisSnapshot Range(DateOnly start, DateOnly end) =>
            LocalTokenIndex.AnalysisSnapshot([index], start, end, scanning: false);
        var current = Range(Yesterday, Today);
        Assert.Equal(Yesterday, current.MissingThrough);
        Assert.Equal(110L, Assert.Single(current.Days).Totals.Total);
        Assert.False(Range(Today, Today).IsPartial);
        Assert.True(Range(Yesterday, Yesterday).IsPartial);
        index.Prune(Today);
        Assert.False(Range(Yesterday, Today).IsPartial);
        Assert.Equal(future, index.LastIndexedDay);
        Assert.Equal(future, Range(Today, future).MissingThrough);
        index.Prune(future.AddDays(1));
        Assert.False(index.AnalysisIncomplete);
    }

    [Fact]
    public void ACorrectedBaselineMarksEveryDiscardedSnapshotDayIncludingBeforeAFutureDate()
    {
        var index = Read(Header() + Count(110, BeforeMidnight) + Count(220, "2026-12-10T16:00:00Z") +
            Response("corrected", 110));
        var snapshot = LocalTokenIndex.AnalysisSnapshot([index], Yesterday, Today, scanning: false);
        Assert.Equal(Yesterday, snapshot.MissingThrough);
        Assert.Equal(110L, Assert.Single(snapshot.Days).Totals.Total);
        Assert.Equal(Today.AddDays(2), LocalTokenIndex.AnalysisSnapshot(
            [index], Today, Today.AddDays(2), scanning: false).MissingThrough);
    }

    [Fact]
    public void AnOverflowAcrossRolloutsIsDatedAndAnExplicitZeroIsComplete()
    {
        static string Snapshot(long value) => Entry("event_msg", new
        {
            type = "token_count",
            info = new { total_token_usage = new { total_tokens = value }, last_token_usage = new { total_tokens = value } }
        });
        var huge = Read(Snapshot(long.MaxValue));
        var zero = Read(Snapshot(0));
        var exact = LocalTokenIndex.AnalysisSnapshot([huge, zero], Yesterday, Today, scanning: false);
        Assert.False(exact.IsPartial);
        Assert.Equal(long.MaxValue, Assert.Single(exact.Days).Totals.Total);
        var overflow = LocalTokenIndex.AnalysisSnapshot([huge, Read(Count(110))], Yesterday, Today, scanning: false);
        Assert.True(overflow.IsPartial);
        Assert.Equal(Today, overflow.MissingThrough);
        Assert.Null(Assert.Single(overflow.Days).Totals.Total);
    }

    [Fact]
    public void InvalidCountsMarkOnlyTheAffectedDayWhileUnpricedModelsAreComplete()
    {
        var broken = Response("bad", 110, timestamp: BeforeMidnight)
            .Replace("\"output_tokens\":10", "\"output_tokens\":9", StringComparison.Ordinal);
        var index = Read(Header() + broken + Response("unpriced", 220, "unknown-model") + Response("valid", 330));
        var summary = LocalTokenIndex.AnalysisSnapshot([index], Yesterday, Today, scanning: false);
        Assert.True(summary.IsPartial);
        Assert.Equal(Yesterday, summary.MissingThrough);
        Assert.Equal(110, summary.Days[0].Totals.Total);
        Assert.Null(summary.Days[0].Totals.CostUsd);
        Assert.Equal(1, summary.Days[1].Totals.PricedSamples);
        Assert.Equal(2, summary.Days[1].Totals.Samples);
        index.Prune(Today);
        Assert.False(index.AnalysisIncomplete);
    }

    [Fact]
    public void SnapshotsRespectTurnChangesAndLeaveUnknownModelsUnpriced()
    {
        var index = Read(Event("task_started", "one") + Context("one", "gpt-5.4") +
            Count(110) + Count(110) + Event("task_complete", "one") +
            Event("turn_started", "two") + Context("one", "gpt-5.4") + Count(220) +
            Context("two", "gpt-5.5") + Count(330) +
            Event("turn_aborted", "two") + Count(440));
        var expected = TokenSourceProfile.Codex.Analyze(Request, "gpt-5.4").Add(TokenSourceProfile.Codex.Analyze(Request, "gpt-5.5"))
            .Add(TokenSourceProfile.Codex.Analyze(Request, null)).Add(TokenSourceProfile.Codex.Analyze(Request, null));
        Assert.Equal(expected, Assert.Single(Analysis(index)).Totals);
        Assert.Equal(440, index.DailyTokens[Today]);
        Assert.False(index.AnalysisIncomplete);
    }

    [Fact]
    public void LegacyCountsExcludeBaselinesAndEstimatesAndPreserveMissingFields()
    {
        var estimate = Entry("event_msg", new
        {
            type = "token_count",
            info = new
            {
                model_context_window = 1_220,
                total_token_usage = new { total_tokens = 1_220 },
                last_token_usage = new { total_tokens = 110 }
            }
        });
        var incomplete = Entry("event_msg", new
        {
            type = "token_count",
            info = new
            {
                total_token_usage = new { total_tokens = 220 },
                last_token_usage = new { total_tokens = 110, input_tokens = 100, output_tokens = 10 }
            }
        });
        var index = Read(Count(1_000) + Count(1_110) + estimate + Count(1_330) + Count(110) + incomplete);

        var totals = Assert.Single(Analysis(index)).Totals;
        Assert.Equal(3, totals.Samples);
        Assert.Equal(330, totals.Total);
        Assert.Equal(300, totals.Input);
        Assert.Null(totals.CachedInput);
        Assert.Null(totals.CacheWriteInput);
        Assert.Null(totals.ReasoningOutput);
        Assert.Equal(330, index.DailyTokens[Today]);
    }

    [Theory]
    [InlineData(19)]
    [InlineData(LocalTokenIndex.ReadBufferSize)]
    public void BoundedHeaderAndSplitResponseSurviveBudgetAndReset(int bufferSize)
    {
        using var stream = Log(Header(instructions: new string('x', 35_000)) + Response("one", 110));
        var index = new LocalTokenIndex(collectAnalysis: true);
        var buffer = new byte[bufferSize];
        var budget = (int)stream.Length - 1;
        Assert.Equal(budget, index.Read(stream, Yesterday, Zone, buffer, budget, default));
        Assert.True(index.HasPartialLine);
        Assert.Empty(Analysis(index));
        Assert.Equal(1, index.Read(stream, Yesterday, Zone, buffer, int.MaxValue, default));
        Assert.Equal(110, Assert.Single(Analysis(index)).Totals.Total);
        Assert.False(index.HasPartialLine);
        Assert.Empty(index.DailyTokens);
        Assert.Equal(Today, index.LastIndexedDay);

        index.Reset();
        Assert.Empty(Analysis(index));
        using var missingHeader = Log(Response("unattributed", 110));
        index.Read(missingHeader, Yesterday, Zone, buffer, int.MaxValue, default);
        Assert.True(index.AnalysisIncomplete);
        Assert.Empty(Analysis(index));
    }

    [Fact]
    public void DisabledOrClearedAnalysisLeavesTheOriginalCountsAndScanPosition()
    {
        using var stream = Log(Header() + Response("one", 110) + Count(110) + Count(220));
        var buffer = new byte[256];
        var plain = new LocalTokenIndex();
        plain.Read(stream, Yesterday, Zone, buffer, int.MaxValue, default);
        Assert.Empty(Analysis(plain));
        var index = new LocalTokenIndex(collectAnalysis: true);
        var budget = (int)stream.Length - Encoding.UTF8.GetByteCount(Count(220));
        index.Read(stream, Yesterday, Zone, buffer, budget, default);
        Assert.Single(Analysis(index));
        index.ClearAnalysis();
        Assert.Equal(budget, index.Position);
        index.Read(stream, Yesterday, Zone, buffer, int.MaxValue, default);
        Assert.Empty(Analysis(index));
        Assert.Equal(plain.Baseline, index.Baseline);
        Assert.Equal(plain.Fingerprint, index.Fingerprint);
        Assert.Equal(220, index.DailyTokens[Today]);
    }

    [Fact]
    public void SummaryCombinesRolloutsByDayAndPrunesExpiredDetails()
    {
        var one = Read(Count(110, BeforeMidnight) + Count(220));
        var two = Read(Header() + Response("two", 110));
        var both = LocalTokenIndex.SummarizeAnalysis([two, one], Yesterday, Today);
        Assert.Equal([Yesterday, Today], both.Select(day => day.Date));
        Assert.Equal(220, both[1].Totals.Total);
        Assert.Equal(110, Assert.Single(LocalTokenIndex.SummarizeAnalysis([one, two], Yesterday, Yesterday)).Totals.Total);
        one.Prune(Today);
        Assert.Equal(Today, Assert.Single(Analysis(one)).Date);
    }

    [Fact]
    public void ResponseOnlyRolloutStaysInTheWindowWhenItsTimestampAgesOut()
    {
        var folder = Directory.CreateTempSubdirectory("StellaTide.Tests.Analysis.");
        try
        {
            var sessions = folder.CreateSubdirectory("sessions");
            var path = Path.Combine(sessions.FullName, "rollout-test.jsonl");
            var text = Header() + Response("one", 110);
            File.WriteAllText(path, text);
            File.SetLastWriteTimeUtc(path, Yesterday.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            var file = new FileInfo(path);
            var window = new LocalTokenLogWindow();
            window.Begin(folder.FullName, Yesterday, Today);
            window.End();
            window.Begin(folder.FullName, Today, Today.AddDays(1));
            window.Remember(path, file.CreationTimeUtc, file.Length, Read(text));
            var files = new FileSystemEnumerable<bool>(sessions.FullName,
                (ref FileSystemEntry entry) => window.Includes(ref entry));
            Assert.True(Assert.Single(files));
            window.End();
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static LocalTokenIndex Read(string lines)
    {
        using var stream = Log(lines);
        var index = new LocalTokenIndex(collectAnalysis: true);
        index.Read(stream, Yesterday, Zone, new byte[257], int.MaxValue, default);
        return index;
    }

    private static MemoryStream Log(string text) => new(Encoding.UTF8.GetBytes(text));

    private static IReadOnlyList<DailyUsageAnalysis> Analysis(LocalTokenIndex index) =>
        LocalTokenIndex.SummarizeAnalysis([index], Yesterday, Today);

    private static string Entry(string type, object payload, string timestamp = AfterMidnight) =>
        JsonSerializer.Serialize(new { timestamp, type, payload }) + "\n";

    private static string Header(string? parent = null, string? instructions = null) =>
        Entry("session_meta", new { id = Owner, parent_thread_id = parent, base_instructions = instructions });

    private static string Event(string type, string turn) =>
        Entry("event_msg", new { type, turn_id = turn });

    private static string Context(string turn, string model) => Entry("turn_context", new { turn_id = turn, model });

    private static readonly object Usage = new
    {
        input_tokens = 100, cached_input_tokens = 40, cache_write_input_tokens = 60,
        output_tokens = 10, reasoning_output_tokens = 5, total_tokens = 110
    };

    private static string Response(string id, long total, string? model = "gpt-5.4",
        string timestamp = AfterMidnight, string thread = Owner) => Entry("token_usage_record", new
    {
        thread_id = thread, session_id = Parent, turn_id = "one", response_id = id, model,
        usage = Usage, thread_token_usage = new { total_tokens = total }
    }, timestamp);

    private static string Count(long total, string timestamp = AfterMidnight) => Entry("event_msg", new
    {
        type = "token_count",
        info = new { total_token_usage = new { total_tokens = total }, last_token_usage = Usage }
    }, timestamp);
}
