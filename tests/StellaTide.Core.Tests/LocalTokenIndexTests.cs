using System.Text;
using System.Text.Json;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Tests;

public sealed class LocalTokenIndexTests
{
    private static readonly DateOnly Today = new(2026, 12, 9);
    private static readonly TimeZoneInfo UtcPlusEight = TimeZoneInfo.CreateCustomTimeZone(
        "Token test UTC+08", TimeSpan.FromHours(8), "UTC+08", "UTC+08");

    [Fact]
    public void ResumesSplitRecordsAcrossBudgetsAndUsesLocalMidnight()
    {
        var yesterday = Today.AddDays(-1);
        var first = Count(10, 10, "2026-12-08T15:59:59Z");
        var next = Count(17, 7, "2026-12-08T16:00:00Z");
        using var stream = Log(first + next + next);
        var index = new LocalTokenIndex();
        var budget = Encoding.UTF8.GetByteCount(first) + 1;
        var buffer = new byte[19];

        Assert.Equal(budget, index.Read(stream, yesterday, UtcPlusEight, buffer, budget, CancellationToken.None));
        Assert.Equal(budget, index.Position);
        Assert.True(index.HasPartialLine);
        Assert.Equal(10, Assert.Single(index.DailyTokens).Value);

        Assert.True(index.MatchesPrefix(stream));
        Assert.Equal(stream.Length - budget,
            index.Read(stream, yesterday, UtcPlusEight, buffer, int.MaxValue, CancellationToken.None));
        Assert.False(index.HasPartialLine);
        Assert.Equal([new DailyTokenUsage(yesterday, 10), new DailyTokenUsage(Today, 7)],
            LocalTokenIndex.Summarize([index], yesterday, Today));
        Assert.Equal(new DailyTokenUsage(yesterday, 10),
            Assert.Single(LocalTokenIndex.Summarize([index], yesterday, yesterday)));

        index.Prune(Today);
        Assert.Equal(Today, Assert.Single(index.DailyTokens).Key);
        Assert.Empty(LocalTokenIndex.Summarize([index], yesterday, yesterday));
    }

    [Fact]
    public void SkipsInheritedAndResetCountersEstimatesAndMalformedOrOversizeEvents()
    {
        var oversize = Count(199, 94).TrimEnd() + new string(' ', 17_000) + "\n";
        using var stream = Log(
            Count(100, 30) + Count(105, 5) + oversize + "{\"type\":\"token_count\"\n" +
            Count(200, 95, contextWindow: 200) + Count(207, 7) + Count(11, 11) + Count(15, 4));
        var index = new LocalTokenIndex();
        index.Read(stream, Today, UtcPlusEight, new byte[256], int.MaxValue, CancellationToken.None);

        Assert.False(index.HasPartialLine);
        Assert.Equal(16, Assert.Single(index.DailyTokens).Value);
    }

    [Fact]
    public void RestoredBaselineChecksFirstAppendWithoutCountingPreviouslyIndexedEvents()
    {
        var first = Count(10, 10);
        using var stream = Log(first + Count(17, 7) + Count(17, 7));
        var index = new LocalTokenIndex();
        var buffer = new byte[512];
        index.Read(stream, Today, UtcPlusEight, buffer, Encoding.UTF8.GetByteCount(first), CancellationToken.None);
        var restored = new LocalTokenIndex(index.Position, Assert.IsType<byte[]>(index.Fingerprint), index.Baseline);

        Assert.True(restored.MatchesPrefix(stream));
        restored.Read(stream, Today, UtcPlusEight, buffer, int.MaxValue, CancellationToken.None);
        Assert.Equal(7, Assert.Single(restored.DailyTokens).Value);
        Assert.Equal(17, Assert.Single(LocalTokenIndex.Summarize([index, restored], Today, Today)).Tokens);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16_384)]
    public void RestoredReplayChecksShareOneBoundedReadWithHeaderRecoveryOnlyOnFirstAppend(int separation)
    {
        var header = "{\"type\":\"session_meta\",\"payload\":{\"id\":\"test\"}}\n";
        var first = Count(110, 110, "2026-12-09T00:00:01Z");
        var second = Count(220, 110, "2026-12-09T00:00:02Z");
        // With the wider separation, only the second snapshot fits in the old tail.
        var text = header + new string('x', 80_000) + "\n" + first + new string(' ', separation) + "\n" + second;
        using var stream = new CountingStream(Encoding.UTF8.GetBytes(text));
        var original = new LocalTokenIndex();
        var buffer = new byte[512];
        original.Read(stream, Today, UtcPlusEight, buffer, int.MaxValue, default);
        var restored = new LocalTokenIndex(original.Position, original.Fingerprint!, original.Baseline, original.Inherited);
        stream.BytesRead = 0;
        Assert.True(restored.MatchesPrefix(stream));
        Assert.Equal(LocalTokenIndex.FullySampledLength, stream.BytesRead);

        using var longer = new CountingStream(Encoding.UTF8.GetBytes(text + first + second +
            Count(330, 110, "2026-12-09T00:00:03Z")));
        Assert.True(restored.MatchesPrefix(longer));
        Assert.InRange(longer.BytesRead, 1, LocalTokenIndex.FullySampledLength + 16 * 1024);
        longer.BytesRead = 0;
        Assert.True(restored.MatchesPrefix(longer));
        Assert.Equal(LocalTokenIndex.FullySampledLength, longer.BytesRead);
        restored.Read(longer, Today, UtcPlusEight, buffer, int.MaxValue, default);
        Assert.Equal(110L, Assert.Single(restored.DailyTokens).Value);
    }

    private sealed class CountingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public int BytesRead { get; set; }

        public override int Read(Span<byte> buffer)
        {
            var count = base.Read(buffer);
            BytesRead += count;
            return count;
        }
    }

    [Fact]
    public void SampleCoversStartMiddleAndFormerEndAndDetectsTruncation()
    {
        const int length = 4096;
        using var stream = Log(new string(' ', length - 1) + "\n" + Count(9, 9));
        var index = new LocalTokenIndex();
        index.Read(stream, Today, UtcPlusEight, new byte[512], length, CancellationToken.None);

        Assert.True(index.MatchesPrefix(stream));
        foreach (var offset in new[] { 0, length / 2, length - 1 })
        {
            stream.Position = offset;
            var original = stream.ReadByte();
            stream.Position = offset;
            stream.WriteByte((byte)'x');
            Assert.False(index.MatchesPrefix(stream));
            stream.Position = offset;
            stream.WriteByte((byte)original);
        }
        Assert.True(index.MatchesPrefix(stream));
        stream.SetLength(length - 1);
        Assert.False(index.MatchesPrefix(stream));
        index.Reset();
        Assert.Equal(0, index.Position);
        Assert.Null(index.Fingerprint);
        Assert.True(index.MatchesPrefix(stream));
    }

    [Fact]
    public void InterruptedScanCountsProgressButOnlyResumesFromVerifiedBoundaries()
    {
        using var stream = new InterruptedStream(Encoding.UTF8.GetBytes(Count(3, 3) + Count(5, 2)));
        var index = new LocalTokenIndex();
        var buffer = new byte[16];
        index.Read(stream, Today, UtcPlusEight, buffer, buffer.Length, CancellationToken.None);
        Assert.True(index.MatchesPrefix(stream));
        Assert.True(index.IsCompleteAt(buffer.Length));
        Assert.False(index.IsCompleteAt(stream.Length));

        stream.InterruptAt = buffer.Length * 2;
        Assert.Throws<IOException>(() =>
            index.Read(stream, Today, UtcPlusEight, buffer, int.MaxValue, CancellationToken.None));
        Assert.Equal(stream.InterruptAt, index.Position);
        Assert.False(index.MatchesPrefix(stream));
        Assert.False(index.IsCompleteAt(index.Position));
        Assert.Throws<OperationCanceledException>(() =>
            index.Read(stream, Today, UtcPlusEight, buffer, int.MaxValue, new CancellationToken(true)));

        stream.InterruptAt = long.MaxValue;
        index.Reset();
        index.Read(stream, Today, UtcPlusEight, buffer, int.MaxValue, CancellationToken.None);
        Assert.Equal(5, Assert.Single(index.DailyTokens).Value);
    }

    [Fact]
    public void TotalsSaturateWithinAndAcrossRollouts()
    {
        using var first = Log(Count(long.MaxValue, long.MaxValue) + Count(0, 0) + Count(3, 3));
        using var second = Log(Count(7, 7));
        var one = new LocalTokenIndex();
        var two = new LocalTokenIndex();
        var buffer = new byte[1024];
        one.Read(first, Today, UtcPlusEight, buffer, int.MaxValue, CancellationToken.None);
        two.Read(second, Today, UtcPlusEight, buffer, int.MaxValue, CancellationToken.None);

        Assert.Equal(long.MaxValue, Assert.Single(one.DailyTokens).Value);
        Assert.Equal(long.MaxValue, Assert.Single(LocalTokenIndex.Summarize([one, two], Today, Today)).Tokens);
    }

    private sealed class InterruptedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public long InterruptAt { get; set; } = long.MaxValue;

        public override int Read(byte[] buffer, int offset, int count) =>
            Position >= InterruptAt ? throw new IOException() : base.Read(buffer, offset, count);
    }

    private static MemoryStream Log(string text) => new(Encoding.UTF8.GetBytes(text));

    private static string Count(
        long total, long last, string timestamp = "2026-12-09T00:00:00Z", long? contextWindow = null) =>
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
                    last_token_usage = new { total_tokens = last },
                    model_context_window = contextWindow
                }
            }
        }) + "\n";
}
