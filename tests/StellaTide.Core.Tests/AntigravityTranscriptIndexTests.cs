using System.Text;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Infrastructure.Antigravity;

namespace StellaTide.Tests;

public sealed class AntigravityTranscriptIndexTests
{
    private static readonly DateOnly Today = new(2026, 12, 9);
    private static readonly DateOnly Yesterday = Today.AddDays(-1);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone(
        "Transcript test UTC+08", TimeSpan.FromHours(8), "UTC+08", "UTC+08");
    private const string Before = "2026-12-08T15:59:59.900Z";
    private const string After = "2026-12-08T16:00:00Z";
    private const string Counts = """ "input_tokens":10,"cache_read_tokens":40,"output_tokens":6 """;
    private const string Data = """ "model":"gemini-4-hydrogen-tiered-high", """ + Counts;
    private const string Desktop = """ "model":"example","input_tokens":120,"cache_read_tokens":300,"output_tokens":80 """;
    private const string Pro = """
        "model":"gemini-3.1-pro-preview","input_tokens":150000,"cache_read_tokens":50000,"output_tokens":1000
        """;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void IndependentModulesUseTheSameLocalDaysAndVerifiedSteps(bool activity, bool analysis)
    {
        var text = Row(1, Before) + Row(2) + Row(3) + Row(4, status: "FAILED") +
            Row(5, status: "CANCELED") + Row(6, fields: """ "input_tokens":20,"output_tokens":4 """);
        var index = Read(text, collectAnalysis: analysis);
        var reading = AntigravityTranscriptIndex.SummarizeUsage([index], Yesterday, Today, activity, analysis);
        if (activity)
        {
            Assert.Equal([Yesterday, Today], reading.Daily.Select(day => day.Date));
            Assert.Equal([56L, 112L], reading.Daily.Select(day => day.Tokens));
            Assert.All(reading.Daily, day => Assert.Equal(TokenUsageSource.Local, day.Source));
        }
        else Assert.Empty(reading.Daily);

        if (analysis)
        {
            Assert.NotNull(reading.Analysis);
            Assert.Equal([56L, 112L], reading.Analysis.Days.Select(day => day.Totals.Total!.Value));
            Assert.True(reading.Analysis.IsPartial);
            Assert.Equal(Today, reading.Analysis.MissingThrough);
        }
        else
        {
            Assert.Null(reading.Analysis);
            Assert.Empty(Summary(index).Days);
        }
    }

    [Fact]
    public void MixedIndexesCoalesceForksAcrossModesAndKeepDistinctModelAndBreakdownKeys()
    {
        var chart = Read(Row(1) + Row(2), collectAnalysis: false);
        var detailed = Read(Row(1));
        var zeroWrites = Read(Row(1, fields: Data + ""","cache_write_tokens":0"""));
        var zeroThinking = Read(Row(1, fields: Data + ""","thinking_tokens":0"""));
        var otherModel = Read(Row(1, fields: """ "model":"another-model", """ + Counts));
        var otherReads = Read(Row(1, fields:
            """ "model":"gemini-4-hydrogen-tiered-high","input_tokens":20,"cache_read_tokens":30,"output_tokens":6 """));
        var indexes = new[] { chart, detailed, zeroWrites, zeroThinking, otherModel, otherReads };
        var activity = AntigravityTranscriptIndex.SummarizeUsage(indexes, Today, Today, true, false);
        Assert.Equal(6 * 56, Assert.Single(activity.Daily).Tokens);
        Assert.Null(activity.Analysis);
        var combined = AntigravityTranscriptIndex.SummarizeUsage(indexes, Today, Today, true, true);
        Assert.Equal(Assert.Single(activity.Daily), Assert.Single(combined.Daily));
        Assert.NotNull(combined.Analysis);
        Assert.True(combined.Analysis.IsPartial);
        Assert.Equal(5, Assert.Single(combined.Analysis.Days).Totals.Samples);
        Assert.False(Summary(chart, Read(Row(1) + Row(2))).IsPartial);
    }

    [Fact]
    public void NormalizedModelAndTimeDeduplicateEscapedCopiesAndRejectInvalidModelNames()
    {
        var chart = Read(Row(1, fields: """ "model":"fixture\u002d\u6a21\u578b", """ + Counts),
            collectAnalysis: false);
        var analysis = Read(Row(1, "2026-12-08T16:00:00+00:00", """ "model":"fixture-模型", """ + Counts));
        var both = AntigravityTranscriptIndex.SummarizeUsage([chart, analysis], Today, Today, true, true);
        Assert.Equal(56, Assert.Single(both.Daily).Tokens);
        Assert.NotNull(both.Analysis);
        Assert.False(both.Analysis.IsPartial);
        Assert.Equal(1, Assert.Single(both.Analysis.Days).Totals.Samples);

        var invalid = Summary(Read(Row(2, fields: """ "model":"fixture\u0000", """ + Counts) +
            Row(3, fields: "\"model\":\"" + new string('x', 129) + "\"," + Counts)));
        Assert.True(invalid.IsPartial);
        Assert.Equal(112, Assert.Single(invalid.Days).Totals.Total);
    }

    [Fact]
    public void ClearingAnalysisPreservesChartAndCursorWithoutCollectingSubsequentDetails()
    {
        var first = Row(1);
        var index = Read(first);
        Assert.Single(Summary(index).Days);
        index.ClearAnalysis();
        using var stream = Log(first + Row(2));
        Assert.True(index.MatchesPrefix(stream));
        Assert.Equal(Encoding.UTF8.GetByteCount(first), index.Position);
        Assert.Equal(Encoding.UTF8.GetByteCount(Row(2)),
            index.Read(stream, Yesterday, Zone, new byte[509], int.MaxValue, default).Consumed);
        var chart = AntigravityTranscriptIndex.SummarizeUsage([index], Yesterday, Today, true, false);
        Assert.Equal(112, Assert.Single(chart.Daily).Tokens);
        Assert.Empty(Summary(index).Days);
        index.Reset();
        index.Read(stream, Yesterday, Zone, new byte[509], int.MaxValue, default);
        Assert.Empty(Summary(index).Days);
    }

    [Fact]
    public void LatestKnownGapOnlyAffectsPeriodsThatIncludeItAndUnknownGapsTakePrecedence()
    {
        var oldGap = Read(Row(1, Before, Counts) + Row(2));
        var recentGap = Read(Row(3, fields: Counts));
        var summary = Summary(oldGap);
        Assert.True(summary.IsPartial);
        Assert.Equal(Yesterday, summary.MissingThrough);
        Assert.False(AntigravityTranscriptIndex.Summarize([oldGap], Today, Today).IsPartial);
        Assert.Equal(Today, Summary(recentGap, oldGap).MissingThrough);
        var undated = Summary(oldGap, Read("{broken\n"));
        Assert.True(undated.IsPartial);
        Assert.Null(undated.MissingThrough);
        var incomplete = Summary(Read(Row(4).TrimEnd()), recentGap);
        Assert.True(incomplete.IsPartial);
        Assert.Null(incomplete.MissingThrough);
    }

    [Fact]
    public void ADateBeyondTheWindowCannotHideAnEarlierGapOrMakeTodayIncomplete()
    {
        var future = Today.AddDays(2);
        var first = Row(1) + Row(-1, "2026-12-11T00:00:00Z");
        var index = Read(first);
        Assert.False(Summary(index).IsPartial);
        using var stream = Log(first + Row(-1, Before));
        Assert.True(index.Read(stream, Yesterday, Zone, new byte[509], int.MaxValue, default).SummaryChanged);
        Assert.Equal(Yesterday, Summary(index).MissingThrough);
        Assert.False(AntigravityTranscriptIndex.Summarize([index], Today, Today).IsPartial);
        Assert.Equal(56L, Assert.Single(Summary(index).Days).Totals.Total);

        index.Prune(Today);
        Assert.False(Summary(index).IsPartial);
        Assert.Equal(future, AntigravityTranscriptIndex.Summarize([index], Today, future).MissingThrough);
        index.Prune(future.AddDays(1));
        Assert.False(index.IsIncomplete);
    }

    [Fact]
    public void RepeatedStepNumbersFlagTheLaterLocalDateEvenWithAFutureCopyFirst()
    {
        var future = Row(7, "2026-12-11T00:00:00Z");
        var index = Read(future + Row(7, Before) + Row(7));
        Assert.Equal(Today, Summary(index).MissingThrough);
        Assert.False(AntigravityTranscriptIndex.Summarize([index], Yesterday, Yesterday).IsPartial);
        Assert.Equal(2L, Summary(index).Days.Sum(day => day.Totals.Samples));
    }

    [Fact]
    public void CancellationStopsBothChartAndAnalysisSummaries()
    {
        using var cancellation = new CancellationTokenSource();
        var index = Read(Row(1));
        IEnumerable<AntigravityTranscriptIndex> Indexes()
        {
            yield return index;
            cancellation.Cancel();
            yield return index;
        }
        Assert.Throws<OperationCanceledException>(() =>
            AntigravityTranscriptIndex.SummarizeUsage(Indexes(), Yesterday, Today, true, false, cancellation.Token));
        Assert.Throws<OperationCanceledException>(() =>
            AntigravityTranscriptIndex.Summarize([index], Yesterday, Today, cancellation.Token));
    }

    [Fact]
    public void OnlySuccessfulTopLevelModelResponsesCountAndThinkingIsAlreadyInOutput()
    {
        const string nested = """
            ,"content":"fictional text","tool_calls":[{"args":{"output_tokens":999,"model":"unrelated"}}]
            """;
        var index = Read(
            Row(0, fields: Data + ""","cache_write_tokens":7,"thinking_tokens":4""" + nested) +
            Row(1, source: "USER") + Row(2, type: "CHECKPOINT", source: "SYSTEM") +
            Row(3, type: "GENERIC") + Row(4, status: "FAILED") + Row(5, status: "CANCELED") +
            Row(6, status: "RUNNING") +
            $$"""{"step_index":7,"created_at":"{{After}}",{{Desktop}}}""" + "\n" +
            """{"type":"USER_INPUT","payload":{"type":"PLANNER_RESPONSE","source":"MODEL","status":"DONE"}}""" + "\n");
        var summary = Summary(index);
        Assert.False(summary.IsPartial);
        Assert.Equal(QuotaSource.Antigravity, summary.Source);
        Assert.Equal(UsageAnalysisScope.Local, summary.Scope);
        Assert.Equal(Today, summary.ThroughDate);
        var expected = TokenSourceProfile.Antigravity.Analyze(new(63, 57, 40, 7, 6, 4), "gemini-4-hydrogen-tiered-high");
        Assert.Equal(new DailyUsageAnalysis(Today, expected), Assert.Single(summary.Days));
    }

    [Fact]
    public void DesktopCountsKeepUnknownWritesAndThinkingSeparateFromTheVisibleSubtotal()
    {
        var index = Read(Row(1, fields: Desktop));
        var reading = AntigravityTranscriptIndex.SummarizeUsage([index], Today, Today, true, true);
        Assert.Equal(500, Assert.Single(reading.Daily).Tokens);
        Assert.NotNull(reading.Analysis);
        Assert.False(reading.Analysis.IsPartial);
        var totals = Assert.Single(reading.Analysis.Days).Totals;
        Assert.Equal(500, totals.Total);
        Assert.Equal(420, totals.Input);
        Assert.Equal(300, totals.CachedInput);
        Assert.Equal(80, totals.Output);
        Assert.Null(totals.CacheWriteInput);
        Assert.Null(totals.ReasoningOutput);
    }

    [Theory]
    [InlineData(""","cache_write_tokens":200""")]
    [InlineData(""","cache_creation_input_tokens":200""")]
    [InlineData(""","cache_write_tokens":200,"cache_creation_input_tokens":200""")]
    public void ExplicitWritesAreAddedToInputExactlyOnceEvenWhenLargerThanOrdinaryInput(string fields)
    {
        var text = Row(1, fields: Desktop + fields);
        var chart = AntigravityTranscriptIndex.SummarizeUsage([Read(text, collectAnalysis: false)], Today, Today, true, false);
        Assert.Equal(700, Assert.Single(chart.Daily).Tokens);
        var summary = Summary(Read(text));
        Assert.False(summary.IsPartial);
        var totals = Assert.Single(summary.Days).Totals;
        Assert.Equal(700, totals.Total);
        Assert.Equal(620, totals.Input);
        Assert.Equal(300, totals.CachedInput);
        Assert.Equal(200, totals.CacheWriteInput);
    }

    [Fact]
    public void MissingBreakdownsStayUnknownAndMissingModelKeepsTheVerifiedCounts()
    {
        var index = Read(Row(1, fields: Counts));
        var totals = Assert.Single(Summary(index).Days).Totals;
        Assert.Equal(56, totals.Total);
        Assert.Equal(50, totals.Input);
        Assert.Equal(40, totals.CachedInput);
        Assert.Equal(6, totals.Output);
        Assert.Null(totals.CacheWriteInput);
        Assert.Null(totals.ReasoningOutput);
        Assert.Null(totals.CostUsd);
        Assert.True(index.IsIncomplete);

        index = Read(Row(1, fields: Data + ""","cache_creation_input_tokens":0,"thinking_tokens":0"""));
        totals = Assert.Single(Summary(index).Days).Totals;
        Assert.Equal(0, totals.CacheWriteInput);
        Assert.Equal(0, totals.ReasoningOutput);
        Assert.False(index.IsIncomplete);
    }

    [Theory]
    [InlineData(""" "input_tokens":10,"output_tokens":6 """)]
    [InlineData(""" "input_tokens":10,"cache_read_tokens":40 """)]
    [InlineData(""" "input_tokens":10,"cache_read_tokens":40,"output_tokens":-2 """)]
    [InlineData(""" "input_tokens":10,"cache_read_tokens":"40","output_tokens":6 """)]
    [InlineData(""" "input_tokens":10.1,"cache_read_tokens":40,"output_tokens":6 """)]
    [InlineData(""" "input_tokens":9223372036854775807,"cache_read_tokens":1,"output_tokens":0 """)]
    [InlineData(""" "input_tokens":9223372036854775806,"cache_read_tokens":1,"output_tokens":1 """)]
    [InlineData(""" "input_tokens":1,"cache_read_tokens":0,"cache_write_tokens":9223372036854775807,"output_tokens":0 """)]
    [InlineData(""" "input_tokens":0,"cache_read_tokens":0,"cache_write_tokens":9223372036854775807,"output_tokens":1 """)]
    [InlineData(""" "input_tokens":9223372036854775808,"cache_read_tokens":0,"output_tokens":0 """)]
    [InlineData(""" "input_tokens":10,"cache_read_tokens":40,"output_tokens":1,"output_tokens":6 """)]
    [InlineData(""" "usage":{"input_tokens":10,"cache_read_tokens":40,"output_tokens":6} """)]
    public void MissingUntrustedOrOverflowingCountersDoNotBecomeZero(string fields)
    {
        var summary = Summary(Read(Row(1, fields: fields)));
        Assert.True(summary.IsPartial);
        Assert.Empty(summary.Days);
    }

    [Fact]
    public void AmbiguousOptionalValuesCannotChangeTheKnownCounts()
    {
        const string conflicts = ""","cache_write_tokens":3,"cache_creation_input_tokens":4,"thinking_tokens":7""";
        var index = Read(Row(1, fields: Data + conflicts));
        var totals = Assert.Single(Summary(index).Days).Totals;
        Assert.True(index.IsIncomplete);
        Assert.Equal(56, totals.Total);
        Assert.Equal(40, totals.CachedInput);
        Assert.Null(totals.CacheWriteInput);
        Assert.Null(totals.ReasoningOutput);
    }

    [Theory]
    [InlineData(""","cache_write_tokens":1,"cache_creation_input_tokens":2""")]
    [InlineData(""","cache_write_tokens":-1""")]
    [InlineData(""","cache_creation_input_tokens":"1","cache_write_tokens":1""")]
    [InlineData(""","cache_creation_input_tokens":1.5""")]
    public void UntrustedWritesPreserveTheSubtotalButCannotSelectAPriceTier(string writes)
    {
        var index = Read(Row(1, fields: Pro + writes));
        var reading = AntigravityTranscriptIndex.SummarizeUsage([index], Today, Today, true, true);
        Assert.Equal(201_000, Assert.Single(reading.Daily).Tokens);
        Assert.True(reading.Analysis!.IsPartial);
        Assert.Equal(Today, reading.Analysis.MissingThrough);
        var totals = Assert.Single(reading.Analysis.Days).Totals;
        Assert.Equal(200_000, totals.Input);
        Assert.Equal(50_000, totals.CachedInput);
        Assert.Null(totals.CacheWriteInput);
        Assert.Equal(1, totals.Samples);
        Assert.Equal(0, totals.PricedSamples);
        Assert.Null(totals.CostUsd);
        Assert.Null(totals.SavingsUsd);
    }

    [Fact]
    public void OmittedWritesRetainTheModelDefaultAndTrustedWritesCanChangeThePriceTier()
    {
        var summary = Summary(Read(Row(1, fields: Pro) +
            Row(2, fields: Pro + ""","cache_write_tokens":1""") +
            Row(3, fields: Pro + ""","cache_creation_input_tokens":2""")));
        Assert.False(summary.IsPartial);
        var totals = Assert.Single(summary.Days).Totals;
        Assert.Equal(3, totals.PricedSamples);
        Assert.Equal(0.322m + 0.638004m + 0.638008m, totals.CostUsd);
    }

    [Fact]
    public void ConflictingWritesInACopyCannotRestoreAPriceOrDoubleCountTheStep()
    {
        var omitted = Row(1, fields: Pro);
        var conflict = Row(1, fields: Pro + ""","cache_write_tokens":1,"cache_creation_input_tokens":2""");
        var priced = Read(omitted);
        var unpriced = Read(conflict);
        var first = omitted + Row(-1); // A dated gap already exists before the price changes.
        var appended = Read(first);
        using var stream = Log(first + conflict);
        Assert.True(appended.Read(stream, Yesterday, Zone, new byte[509], int.MaxValue, default).SummaryChanged);
        var cases = new[] { Summary(priced, unpriced), Summary(unpriced, priced),
            Summary(appended), Summary(Read(conflict + omitted)) };
        foreach (var summary in cases)
        {
            var totals = Assert.Single(summary.Days).Totals;
            Assert.Equal(201_000, totals.Total);
            Assert.Equal(1, totals.Samples);
            Assert.Equal(0, totals.PricedSamples);
            Assert.Null(totals.CostUsd);
        }
        appended.Prune(Today.AddDays(1));
        Assert.Empty(Summary(appended).Days);
    }

    [Fact]
    public void ExactForkCopiesCoalesceButEqualStepNumbersAreLocalToEachFile()
    {
        var shared = Row(1, Before) + Row(2);
        var parent = Read(shared + Row(2));
        var fork = Read(shared + Row(3));
        var different = Read(Row(2, fields: Data + ""","thinking_tokens":3"""));
        var otherModel = Read(Row(2, fields: """ "model":"another-model", """ + Counts));
        var summary = Summary(parent, fork, different, otherModel);
        Assert.False(summary.IsPartial);
        Assert.Equal([Yesterday, Today], summary.Days.Select(day => day.Date));
        Assert.Equal(1, summary.Days[0].Totals.Samples);
        Assert.Equal(4, summary.Days[1].Totals.Samples);
        Assert.Equal(224, summary.Days[1].Totals.Total);
        Assert.Null(summary.Days[1].Totals.ReasoningOutput);
        Assert.Equal(2, Assert.Single(AntigravityTranscriptIndex.Summarize(
            [parent, fork], Today, Today).Days).Totals.Samples);
    }

    [Fact]
    public void RepeatedStepAtNewTimesRetainsCallsDeduplicatesForksAndFlagsOnlyTheAffectedDay()
    {
        var first = Row(7, Before, Desktop);
        var later = Row(7, "2026-12-08T15:59:59.901Z");
        var text = first + later + first + later + Row(8);
        var index = Read(text);
        var chart = AntigravityTranscriptIndex.SummarizeUsage(
            [Read(text, collectAnalysis: false)], Yesterday, Today, true, false);
        Assert.Equal([556L, 56L], chart.Daily.Select(day => day.Tokens));

        var summary = Summary(index, Read(first + later));
        Assert.True(summary.IsPartial);
        Assert.Equal(Yesterday, summary.MissingThrough);
        Assert.Equal(2, summary.Days[0].Totals.Samples);
        Assert.Equal(556, summary.Days[0].Totals.Total);
        Assert.Equal(56, summary.Days[1].Totals.Total);
        index.Prune(Today);
        Assert.False(Summary(index).IsPartial);
        Assert.Equal(56, Assert.Single(Summary(index).Days).Totals.Total);
    }

    [Fact]
    public void OutOfOrderRepeatsAcrossAppendsKeepTheLatestGapAndOnlySuppressTheContradictoryTimestamp()
    {
        var first = Row(7, After, Desktop);
        var index = Read(first);
        var older = Row(7, Before, Desktop);
        using var repeated = Log(first + older);
        index.Read(repeated, Yesterday, Zone, new byte[509], int.MaxValue, default);
        Assert.Equal([500L, 500L], Summary(index).Days.Select(day => day.Totals.Total!.Value));
        using var stream = Log(first + older + Row(7, Before) + older);
        index.Read(stream, Yesterday, Zone, new byte[509], int.MaxValue, default);
        var summary = Summary(index);
        Assert.True(summary.IsPartial);
        Assert.Equal(Today, summary.MissingThrough);
        Assert.Equal(500, Assert.Single(summary.Days).Totals.Total);
        index.Prune(Today);
        Assert.Equal(Today, Summary(index).MissingThrough);
        index.Prune(Today.AddDays(1));
        Assert.False(index.IsIncomplete);
    }

    [Fact]
    public void ConflictingVersionsOfOneStepAreExcludedUntilTheAffectedDateExpires()
    {
        var index = Read(Row(1, Before) + Row(1, Before, Data + ""","cache_write_tokens":1""") +
            Row(1, Before) + Row(2));
        Assert.True(index.IsIncomplete);
        Assert.Equal(Today, Assert.Single(Summary(index).Days).Date);
        index.Prune(Today);
        Assert.False(index.IsIncomplete);
        Assert.Equal(Today, index.LastIndexedDay);
        index.Prune(Today.AddDays(1));
        Assert.Empty(Summary(index).Days);
        Assert.Equal(default, index.LastIndexedDay);
    }

    [Fact]
    public void RejectsNonUtcOrMissingIdentityAndResumesAfterADamagedLine()
    {
        var index = Read(Row(-1) + Row(2, "2026-12-09T00:00:00") + Row(3, "invalid") +
            "{\"bad\":\n" + Row(4, "2026-12-09T01:00:00+00:00"));
        Assert.True(index.IsIncomplete);
        Assert.Equal(1, Assert.Single(Summary(index).Days).Totals.Samples);
    }

    [Fact]
    public void DayTotalOverflowIsUnknownAndMarkedIncomplete()
    {
        const string huge = """ "model":"test","input_tokens":9223372036854775807,"cache_read_tokens":0,"output_tokens":0 """;
        var index = Read(Row(1, fields: huge) + Row(2));
        var summary = Summary(index);
        Assert.True(summary.IsPartial);
        Assert.Equal(Today, summary.MissingThrough);
        var chart = AntigravityTranscriptIndex.SummarizeUsage([index], Yesterday, Today, true, false);
        Assert.Equal(long.MaxValue, Assert.Single(chart.Daily).Tokens);
        var totals = Assert.Single(summary.Days).Totals;
        Assert.Null(totals.Total);
        Assert.Null(totals.Input);
        Assert.Equal(2, totals.Samples);
    }

    [Fact]
    public void SplitLineRereadsOnlyTheIncompleteRecordAndClearsTheSharedBuffer()
    {
        var first = Row(1);
        var second = Row(2, fields: Data + ""","content":"synthetic marker" """);
        using var stream = Log(first + second);
        var buffer = new byte[13];
        var index = new AntigravityTranscriptIndex(collectAnalysis: true);
        var budget = (int)stream.Length - 1;
        Assert.Equal(budget, index.Read(stream, Yesterday, Zone, buffer, budget, default).Consumed);
        Assert.Equal(budget, index.Position);
        Assert.True(index.HasPartialLine);
        Assert.True(index.MatchesPrefix(stream));
        Assert.True(Summary(index).IsPartial);
        Assert.Equal(56, Assert.Single(Summary(index).Days).Totals.Total);
        Assert.All(buffer, value => Assert.Equal(0, value));

        Assert.Equal(Encoding.UTF8.GetByteCount(second),
            index.Read(stream, Yesterday, Zone, buffer, AntigravityTranscriptIndex.MinimumReadBudget, default).Consumed);
        Assert.Equal(stream.Length, index.Position);
        Assert.False(index.HasPartialLine);
        Assert.False(Summary(index).IsPartial);
        Assert.Equal(112, Assert.Single(Summary(index).Days).Totals.Total);
        Assert.Equal(0, index.Read(stream, Yesterday, Zone, buffer, int.MaxValue, default).Consumed);
        stream.Position = 0;
        stream.WriteByte((byte)'x');
        Assert.False(index.MatchesPrefix(stream));
        index.Reset();
        Assert.Equal(0, index.Position);
        Assert.Empty(Summary(index).Days);
    }

    [Fact]
    public void OversizeAndLineLimitsLeaveTheNextCompleteStepReadable()
    {
        var fields = Data + ",\"content\":\"" + new string('x', 300_000) + "\"";
        var oversized = Row(1, Before, fields);
        using var stream = Log(oversized + Row(2));
        var buffer = new byte[AntigravityTranscriptIndex.ReadBufferSize];
        var index = new AntigravityTranscriptIndex(collectAnalysis: true);
        var firstBudget = AntigravityTranscriptIndex.MinimumReadBudget;
        Assert.Equal(firstBudget, index.Read(stream, Yesterday, Zone, buffer, firstBudget, default).Consumed);
        Assert.True(index.HasPartialLine);
        index.Read(stream, Yesterday, Zone, buffer, int.MaxValue, default);
        Assert.True(index.IsIncomplete);
        Assert.False(index.HasPartialLine);
        Assert.Equal(56, Assert.Single(Summary(index).Days).Totals.Total);
        index.Prune(Today);
        Assert.False(index.IsIncomplete);
        Assert.False(Summary(Read(Row(1, fields: fields, type: "GENERIC") + Row(2))).IsPartial);

        index.Reset();
        using var lines = Log(new string('\n', 32_768) + Row(3));
        Assert.Equal(lines.Length, index.Read(lines, Yesterday, Zone, buffer, int.MaxValue, default).Consumed);
        Assert.Equal(32_768, index.Position);
        Assert.Empty(Summary(index).Days);
        index.Read(lines, Yesterday, Zone, buffer, int.MaxValue, default);
        Assert.Equal(56, Assert.Single(Summary(index).Days).Totals.Total);
    }

    [Fact]
    public void CancellationClearsTheBufferAndLeavesNoCounts()
    {
        var buffer = Encoding.UTF8.GetBytes("synthetic marker");
        using var stream = Log(Row(1));
        var index = new AntigravityTranscriptIndex(collectAnalysis: true);
        Assert.Throws<OperationCanceledException>(() =>
            index.Read(stream, Yesterday, Zone, buffer, int.MaxValue, new CancellationToken(canceled: true)));
        Assert.All(buffer, value => Assert.Equal(0, value));
        Assert.Empty(Summary(index).Days);
    }

    private static MemoryStream Log(string text) => new(Encoding.UTF8.GetBytes(text));

    private static AntigravityTranscriptIndex Read(string text, bool collectAnalysis = true)
    {
        using var stream = Log(text);
        var index = new AntigravityTranscriptIndex(collectAnalysis);
        index.Read(stream, Yesterday, Zone, new byte[509], int.MaxValue, default);
        return index;
    }

    private static UsageAnalysisSnapshot Summary(params AntigravityTranscriptIndex[] indexes) =>
        AntigravityTranscriptIndex.Summarize(indexes, Yesterday, Today);

    private static string Row(long step, string time = After, string fields = Data,
        string source = "MODEL", string type = "PLANNER_RESPONSE", string status = "DONE") =>
        $$"""{"step_index":{{step}},"source":"{{source}}","type":"{{type}}","status":"{{status}}","created_at":"{{time}}",{{fields}}}""" + "\n";
}
