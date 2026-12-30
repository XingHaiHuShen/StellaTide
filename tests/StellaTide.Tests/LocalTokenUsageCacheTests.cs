using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Windows;

namespace StellaTide.Tests;

public sealed class LocalTokenUsageCacheTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 9);
    private static readonly byte[] TestRevision = SHA256.HashData("test revision"u8);
    private static readonly string Padding = new string('x', 1024) + "\n";
    private const string ForkHeader =
        """{"type":"session_meta","payload":{"id":"private-child","parent_thread_id":"private-parent"}}""" + "\n";
    private const string OwnSettings =
        """{"type":"event_msg","payload":{"type":"thread_settings_applied","thread_id":"private-child"}}""" + "\n";
    private readonly string _home = Directory.CreateTempSubdirectory("StellaTide.Tests.TokenCache.").FullName;
    private string CacheFile => Path.Combine(_home, "token-activity.cache");

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ChartJoiningAnalysisRestoresTheVerifiedCacheWithoutRewindingDetails(bool cancel, bool keepAnalysis)
    {
        PrepareCompleteChart();
        var saved = File.ReadAllBytes(CacheFile);
        var probes = 0;
        using var stop = new CancellationTokenSource();
        var source = new LocalTokenUsageSource(_home, TimeZoneInfo.Utc, CacheFile, _ =>
        {
            if (++probes == 3 && cancel) stop.Cancel();
            return TestRevision;
        });
        var first = Today.AddDays(1 - TokenActivitySummary.HistoryDays);
        var details = source.ReadUsage(first, Today, false, true, default);
        Assert.Empty(details.Daily);
        Assert.True(details.Analysis!.IsPartial);
        Assert.Equal(2, probes); // Only the before/after observations of the log.
        Assert.Equal(saved, File.ReadAllBytes(CacheFile));

        if (cancel)
        {
            Assert.Throws<OperationCanceledException>(() => source.ReadUsage(first, Today, true, true, stop.Token));
            Assert.Equal(saved, File.ReadAllBytes(CacheFile));
        }
        var joined = source.ReadUsage(first, Today, true, keepAnalysis, default);
        Assert.Equal(220L, Assert.Single(joined.Daily).Tokens);
        Assert.Equal(220L, Assert.Single(Assert.Single(SavedEntries().Values).Days).Value);
        Assert.Equal(220L, Tokens(new LocalTokenUsageSource(_home, TimeZoneInfo.Utc, CacheFile, _ => TestRevision)));
        if (!keepAnalysis)
        {
            Assert.Null(joined.Analysis);
            return;
        }
        Assert.True(joined.Analysis!.IsPartial);
        Assert.Equal(110L, Assert.Single(joined.Analysis.Days).Totals.Total);
        var complete = source.ReadUsage(first, Today, true, true, default);
        Assert.False(complete.Analysis!.IsPartial);
        Assert.Equal(220L, Assert.Single(complete.Analysis.Days).Totals.Total);
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("replacement")]
    [InlineData("zone")]
    public void JoiningChartRejectsAnObsoleteCheckpoint(string change)
    {
        var file = PrepareCompleteChart();
        var revision = TestRevision;
        var zone = change == "zone"
            ? TimeZoneInfo.CreateCustomTimeZone("other", TimeSpan.FromHours(8), "other", "other")
            : TimeZoneInfo.Utc;
        var source = new LocalTokenUsageSource(_home, zone, CacheFile, _ => revision);
        var first = Today.AddDays(1 - TokenActivitySummary.HistoryDays);
        Assert.True(source.ReadUsage(first, Today, false, true, default).Analysis!.IsPartial);
        if (change == "revision") revision = SHA256.HashData("changed"u8);
        if (change == "replacement")
        {
            File.WriteAllText(file, Count(40, 40));
            File.SetLastWriteTimeUtc(file, Today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        }
        var joined = source.ReadUsage(first, Today, true, true, default);
        Assert.Equal(change == "replacement" ? 40L : 110L, Assert.Single(joined.Daily).Tokens);
        var saved = new LocalTokenUsageCache(CacheFile).Load(LocalTokenUsageCache.ScopeFor(_home, zone), first, Today);
        if (change == "replacement") Assert.Equal(40, Assert.Single(Assert.Single(saved!.Files.Values).Days).Value);
        else Assert.Empty(saved!.Files);
    }

    private string PrepareCompleteChart()
    {
        var file = Write(Count(110, 110));
        using (var stream = File.OpenWrite(file))
        {
            stream.Position = 2L * LocalTokenIndex.RolloutByteLimit - 1;
            stream.WriteByte((byte)'\n');
            stream.Write(Encoding.UTF8.GetBytes(Count(220, 110)));
        }
        File.SetLastWriteTimeUtc(file, Today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var cold = new LocalTokenUsageSource(_home, TimeZoneInfo.Utc, CacheFile, _ => TestRevision);
        Assert.Equal([110L, 110L, 220L], new[] { Tokens(cold), Tokens(cold), Tokens(cold) });
        Assert.Single(SavedEntries());
        return file;
    }

    [Fact]
    public void RestartKeepsOnlyOwnedForkTotalsAndNeverCachesThreadIds()
    {
        var path = Write(ForkHeader + Count(110, 110) + OwnSettings + Count(220, 110));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "rollout-parent.jsonl"), Count(110, 110));
        var cold = Tokens(Open());
        var restored = Tokens(Open());
        Assert.Equal((220L, 220L), (cold, restored));
        Assert.Equal(2, SavedEntries().Count);
        Assert.DoesNotContain("private-", Encoding.UTF8.GetString(File.ReadAllBytes(CacheFile)), StringComparison.Ordinal);
        File.AppendAllText(path, Count(330, 110));
        Assert.Equal(330, Tokens(Open()));
    }

    [Fact]
    public void RestartInsideAForkPrefixWaitsForItsOwnSettingsEvenWithAnOversizedHeader()
    {
        var path = Write(JsonSerializer.Serialize(new
        {
            type = "session_meta",
            payload = new { id = "private-child", forked_from_id = "private-parent", base_instructions = new string('x', 35_000) }
        }) + "\n" + Count(110, 110));
        LocalTokenUsageSource Reader() => new(_home, TimeZoneInfo.Utc, CacheFile, _ => TestRevision);
        Assert.Empty(Read(Reader()));
        Assert.True(Assert.Single(SavedEntries().Values).Inherited);
        File.AppendAllText(path, Count(220, 110));
        Assert.Empty(Read(Reader()));
        File.AppendAllText(path, OwnSettings + Count(330, 110));
        Assert.Equal(110, Tokens(Reader()));
        Assert.False(Assert.Single(SavedEntries().Values).Inherited);
        Assert.DoesNotContain("private-", Encoding.UTF8.GetString(File.ReadAllBytes(CacheFile)), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAppendWithANonInitialHeaderFallsBackToABudgetedRebuild()
    {
        var path = Write(Padding + ForkHeader + Count(110, 110));
        using (var stream = File.OpenWrite(path))
        {
            stream.Position = LocalTokenIndex.RolloutByteLimit;
            stream.WriteByte((byte)'\n');
            stream.Write(Encoding.UTF8.GetBytes(OwnSettings + Count(220, 110)));
        }
        LocalTokenUsageSource Reader() => new(_home, TimeZoneInfo.Utc, CacheFile, _ => TestRevision);
        var cold = Reader();
        Assert.Empty(Read(cold));
        Assert.Equal(110, Tokens(cold));
        var restored = Reader();
        Assert.Equal(110, Tokens(restored));
        File.AppendAllText(path, Count(330, 110));
        Assert.Empty(Read(restored));
        Assert.Equal(220, Tokens(restored));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestartRecoversReplayEvidenceAtTheOldEndOfALongChart(bool header)
    {
        var first = Count(110, 110, "2026-12-08T18:00:01Z");
        var second = Count(220, 110, "2026-12-08T18:00:02Z");
        var path = Write((header ? "{\"type\":\"session_meta\",\"payload\":{\"id\":\"private-test\"}}\n" : "") +
            new string('x', 64 * 1024) + "\n" + first + second);
        LocalTokenUsageSource Reader() => new(_home, TimeZoneInfo.Utc, CacheFile, _ => TestRevision);
        Assert.Equal(220, Tokens(Reader()));
        var saved = File.ReadAllBytes(CacheFile);
        Assert.DoesNotContain("private-test", Encoding.UTF8.GetString(saved), StringComparison.Ordinal);
        Assert.DoesNotContain("18:00:01", Encoding.UTF8.GetString(saved), StringComparison.Ordinal);

        var restored = Reader();
        Assert.Equal(220, Tokens(restored));
        File.AppendAllText(path, first + second + Count(330, 110, "2026-12-08T18:00:03Z"));
        Assert.Equal(330, Tokens(restored));
        Assert.Equal(330, Tokens(Reader()));
        Assert.Equal(330, Tokens(new LocalTokenUsageSource(_home, TimeZoneInfo.Utc)));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void RejectsAPreReplayOrPreOwnershipCacheEvenWithAValidChecksum(int version)
    {
        Write(Count(110, 110));
        Assert.Equal(110, Tokens(Open()));
        var files = SavedEntries();
        Assert.Single(files.Values).Days[Today.AddDays(-1)] = 330;
        var obsolete = JsonSerializer.SerializeToUtf8Bytes(new LocalTokenUsageCache.Snapshot(
            version, LocalTokenUsageCache.ScopeFor(_home, TimeZoneInfo.Utc),
            Today.AddDays(1 - TokenActivitySummary.HistoryDays), Today, files));
        File.WriteAllBytes(CacheFile, [.. SHA256.HashData(obsolete), .. obsolete]);
        Assert.Equal(110, Tokens(Open()));
    }

    [Fact]
    public void LargeRolloutRestartsInOneScanAndCountsTheFirstAppendExactlyOnce()
    {
        var path = Write(Count(10, 10));
        using (var writer = File.AppendText(path))
        {
            // Place the next token event beyond the first 16 MiB per-file scan.
            writer.Write("{\"type\":\"response_item\",\"content\":\"");
            var block = new string('x', 64 * 1024);
            for (var i = 0; i < 256; i++)
            {
                writer.Write(block);
            }
            writer.Write("\"}\n");
            writer.Write(Count(17, 7));
        }

        // Exercise the fast path on runners without a journal as well.
        LocalTokenUsageSource WithRevision() =>
            new(_home, TimeZoneInfo.Utc, CacheFile, handle => FileChangeStamp.ReadRevision(handle) ?? TestRevision);
        var cold = WithRevision();
        Assert.Equal(10, Tokens(cold));
        Assert.Equal(17, Tokens(cold));
        File.SetLastWriteTimeUtc(CacheFile, DateTime.UtcNow.AddMinutes(-1));
        var saved = File.GetLastWriteTimeUtc(CacheFile);
        var restored = WithRevision();
        Assert.Equal(17, Tokens(restored));
        Assert.Equal(saved, File.GetLastWriteTimeUtc(CacheFile));

        File.AppendAllText(path, Count(23, 6));
        Assert.Equal(23, Tokens(restored));
        File.AppendAllText(path, Count(26, 3) + Count(26, 3));
        Assert.Equal(26, Tokens(WithRevision()));

        // Even the same file and timestamps belong to a different index under a new CODEX_HOME.
        var other = Path.Combine(_home, "other");
        var sessions = Directory.CreateDirectory(Path.Combine(other, "sessions"));
        File.Move(path, Path.Combine(sessions.FullName, Path.GetFileName(path)));
        Assert.Equal(10, Tokens(Open(home: other)));
    }

    [Fact]
    public void RevisionMismatchRebuildsOneFileAndKeepsTheOtherAcrossRestart()
    {
        var large = LargeLog();
        var path = Path.Combine(Path.GetDirectoryName(large)!, "rollout-rewritten.jsonl");
        File.WriteAllText(path, Padding + Count(10, 10) + new string('y', 8192) + "\n");
        var revision = TestRevision;
        LocalTokenUsageSource Reader() => new(_home, TimeZoneInfo.Utc, CacheFile, handle =>
            RandomAccess.GetLength(handle) > LocalTokenIndex.RolloutByteLimit ? TestRevision : revision);
        var cold = Reader();
        Assert.Equal(20, Tokens(cold));
        Assert.Equal(27, Tokens(cold));
        var key = LocalTokenUsageCache.KeyFor(Path.GetFileName(path));
        var before = SavedEntries()[key];

        RewriteAtSameTimes(path, 13);
        revision = SHA256.HashData("new revision"u8);
        // Getting all 17 tokens from the unchanged file in one pass requires a cache hit.
        Assert.Equal(30, Tokens(Reader()));
        var after = SavedEntries()[key];
        Assert.Equal(before.Sample, after.Sample);
        Assert.Equal(revision, after.Revision);
    }

    [Fact]
    public void UnavailableRevisionRebuildsOnlyUnsampledFilesWithinTheUsualBudgets()
    {
        var path = LargeLog();
        var small = Path.Combine(Path.GetDirectoryName(path)!, "rollout-fully-sampled.jsonl");
        File.WriteAllText(small, Count(3, 3).PadRight(LocalTokenIndex.FullySampledLength - 1) + "\n");
        var cold = new LocalTokenUsageSource(_home, TimeZoneInfo.Utc, CacheFile, _ => TestRevision);
        Assert.Equal(13, Tokens(cold));
        Assert.Equal(20, Tokens(cold));
        Assert.Equal(2, SavedEntries().Count);

        var probes = 0;
        var restarted = new LocalTokenUsageSource(_home, TimeZoneInfo.Utc, CacheFile, _ => { ++probes; return null; });
        Assert.Equal(13, Tokens(restarted));
        Assert.Equal(20, Tokens(restarted));
        var attempts = probes;
        Assert.Equal(20, Tokens(restarted));
        Assert.Equal(attempts, probes);
        Assert.Equal(LocalTokenUsageCache.KeyFor(Path.GetFileName(small)), Assert.Single(SavedEntries().Keys));
        Assert.Equal(13, Tokens(new LocalTokenUsageSource(_home, TimeZoneInfo.Utc, CacheFile, _ => null)));
    }

    [Fact]
    public void AChangedRevisionOutsideTheSamplesRebuildsTheLiveChartWithinTheUsualBudget()
    {
        var path = LargeLog();
        File.AppendAllText(path, Count(18, 1));
        File.SetLastWriteTimeUtc(path, Today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var revision = TestRevision;
        var source = new LocalTokenUsageSource(_home, TimeZoneInfo.Utc, CacheFile, _ => revision);
        Assert.Equal(10, Tokens(source));
        Assert.Equal(18, Tokens(source));
        Assert.Equal(18, Tokens(source));

        RewriteAtSameTimes(path, 13);
        revision = SHA256.HashData("new revision"u8);
        Assert.Equal(13, Tokens(source));
        // The old +7 no longer matches. The final +1 follows a valid baseline.
        Assert.Equal(14, Tokens(source));
        Assert.Equal(revision, Assert.Single(SavedEntries().Values).Revision);
    }

    [Fact]
    public void EqualStampRewriteBetweenBudgetedPassesInvalidatesTheIndexedPrefix()
    {
        var path = LargeLog();
        var revision = TestRevision;
        var source = new LocalTokenUsageSource(_home, TimeZoneInfo.Utc, CacheFile, _ => revision);
        Assert.Equal(10, Tokens(source));
        RewriteAtSameTimes(path, 13);
        revision = SHA256.HashData("rewritten"u8);
        Assert.Equal(13, Tokens(source));
        Assert.Empty(SavedEntries());
        // The remaining event's total (17) no longer equals the new baseline plus 7.
        Assert.Equal(13, Tokens(source));
        Assert.Equal(revision, Assert.Single(SavedEntries().Values).Revision);
    }

    [Fact]
    public void AChangeDuringAReadCannotCertifyOldCountsWithTheNewRevision()
    {
        var path = Write(Padding + Count(10, 10) + new string('y', 8192) + "\n");
        var next = SHA256.HashData("next revision"u8);
        int probes = 0;
        var source = new LocalTokenUsageSource(_home, TimeZoneInfo.Utc, CacheFile, _ =>
        {
            if (++probes == 2) RewriteAtSameTimes(path, 13);
            return probes == 1 ? TestRevision : next;
        });
        Assert.Empty(Read(source));
        Assert.Empty(SavedEntries());
        Assert.Equal(13, Tokens(source));
        Assert.Equal(next, Assert.Single(SavedEntries().Values).Revision);
    }

    [Fact]
    public void AppendingDuringEachReadKeepsThePreviousBoundaryAndCountsNewEventsOnce()
    {
        var path = Write(Padding + Count(10, 10));
        int probes = 0;
        var source = new LocalTokenUsageSource(_home, TimeZoneInfo.Utc, CacheFile, _ =>
        {
            if (++probes == 1) File.AppendAllText(path, Count(17, 7));
            if (probes == 3) File.AppendAllText(path, Count(19, 2));
            return TestRevision;
        });
        Assert.Equal(10, Tokens(source));
        Assert.Equal(17, Tokens(source));
        Assert.Equal(19, Tokens(source));
        Assert.Equal(19, Tokens(source));
    }

    private string LargeLog()
    {
        var path = Write(Padding + Count(10, 10));
        using var file = File.OpenWrite(path);
        file.Position = LocalTokenIndex.RolloutByteLimit;
        file.WriteByte((byte)'\n');
        file.Write(Encoding.UTF8.GetBytes(Count(17, 7)));
        return path;
    }

    [Fact]
    public void RestartDoesNotResumeInTheMiddleOfAnUnfinishedEvent()
    {
        var path = Write(Count(10, 10));
        Assert.Equal(10, Tokens(Open()));
        var line = Count(17, 7);
        File.AppendAllText(path, line[..75]);
        Assert.Equal(10, Tokens(Open()));
        File.AppendAllText(path, line[75..]);
        Assert.Equal(17, Tokens(Open()));
    }

    [Fact]
    public void RestartRejectsSameSizeSameTimestampRewritesAndTruncation()
    {
        var suffix = "{\"type\":\"response_item\",\"content\":\"" + new string('x', 8192) + "\"}\n";
        var path = Write(Count(10, 10) + suffix);
        var modified = File.GetLastWriteTimeUtc(path);
        Assert.Equal(10, Tokens(Open()));

        File.WriteAllText(path, Count(32, 32) + suffix);
        File.SetLastWriteTimeUtc(path, modified);
        Assert.Equal(32, Tokens(Open()));
        File.WriteAllText(path, Count(4, 4));
        Assert.Equal(4, Tokens(Open()));
    }

    [Fact]
    public void ChangingTimeZoneRulesOrExpandingTheWindowRecalculatesCalendarDays()
    {
        Write(Count(10, 10) + Count(13, 3, "2026-12-09T01:00:00Z"));
        var utc = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.Zero, "Test", "Test");
        var plusEight = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(8), "Test", "Test");
        Assert.Equal(3, Assert.Single(Open(utc).ReadRecent(Today, Today, CancellationToken.None)).Tokens);
        Assert.Equal(
            new[] { new DailyTokenUsage(Today.AddDays(-1), 10), new DailyTokenUsage(Today, 3) },
            Read(Open(utc)));
        Assert.Equal(new DailyTokenUsage(Today, 13), Assert.Single(Read(Open(plusEight))));
    }

    [Fact]
    public void ArchivedCopiesAreCountedOnceAndDeletedFilesDisappear()
    {
        var path = Write(Count(12, 12));
        Assert.Equal(12, Tokens(Open()));
        var archive = Directory.CreateDirectory(Path.Combine(_home, "archived_sessions"));
        var copy = Path.Combine(archive.FullName, Path.GetFileName(path));
        File.Copy(path, copy);
        Assert.Equal(12, Tokens(Open()));
        File.Delete(path);
        Assert.Equal(12, Tokens(Open()));
        File.Delete(copy);
        Assert.Empty(Read(Open()));
    }

    [Fact]
    public void LocalMidnightPrunesExpiredCountsAndTheCacheRetainsNoLifetimeTotal()
    {
        var first = Today.AddDays(1 - TokenActivitySummary.HistoryDays);
        var path = Write(Count(10, 10, "2026-11-12T08:00:00Z") +
            Count(123456780, 1) + Count(123456789, 9));
        var source = Open();
        Assert.Equal([new DailyTokenUsage(first, 10), new DailyTokenUsage(Today.AddDays(-1), 9)], Read(source));
        Assert.DoesNotContain("123456789", Encoding.UTF8.GetString(File.ReadAllBytes(CacheFile)), StringComparison.Ordinal);

        var tomorrow = Today.AddDays(1);
        var next = source.ReadRecent(first.AddDays(1), tomorrow, CancellationToken.None);
        Assert.Equal(new DailyTokenUsage(Today.AddDays(-1), 9), Assert.Single(next));
        var cache = new LocalTokenUsageCache(CacheFile);
        var scope = LocalTokenUsageCache.ScopeFor(_home, TimeZoneInfo.Utc);
        var saved = Assert.IsType<LocalTokenUsageCache.Snapshot>(cache.Load(scope, first.AddDays(1), tomorrow));
        Assert.Equal(first.AddDays(1), saved.FirstDay);
        Assert.Equal(Today.AddDays(-1), Assert.Single(Assert.Single(saved.Files.Values).Days).Key);

        File.AppendAllText(path, Count(123456796, 7, "2026-12-10T02:00:00Z"));
        Assert.Equal(new DailyTokenUsage(tomorrow, 7), Open().ReadRecent(first.AddDays(1), tomorrow, CancellationToken.None)[^1]);
    }

    [Fact]
    public void ChecksumRejectsAlteredTotalsAndDisabledCachingHasNoDiskSideEffects()
    {
        Write(Count(1234, 1234));
        Assert.Equal(1234, Tokens(new LocalTokenUsageSource(_home, TimeZoneInfo.Utc)));
        Assert.False(File.Exists(CacheFile));
        Assert.Equal(1234, Tokens(Open()));
        var bytes = File.ReadAllBytes(CacheFile);
        var position = bytes.AsSpan().LastIndexOf(":1234"u8);
        Assert.True(position >= SHA256.HashSizeInBytes);
        bytes[position + 1] = (byte)'9';
        File.WriteAllBytes(CacheFile, bytes);
        Assert.Equal(1234, Tokens(Open()));
        Assert.Empty(Directory.EnumerateFiles(_home, "*.tmp"));
    }

    [Fact]
    public void RestartRejectsAnEqualStampRewriteOutsideAllThreeSamples()
    {
        var path = Write(Padding + Count(10, 10) + new string('y', 8192) + "\n");
        Assert.Equal(10, Tokens(Open()));
        var prior = SavedEntries().Values.SingleOrDefault();
        RewriteAtSameTimes(path, 13);
        Assert.Equal(13, Tokens(Open()));
        if (prior is not null)
        {
            var current = Assert.Single(SavedEntries().Values);
            Assert.Equal(prior.Sample, current.Sample);
            Assert.NotEqual(prior.Revision, current.Revision);
        }
    }

    private static void RewriteAtSameTimes(string path, int tokens)
    {
        var written = File.GetLastWriteTimeUtc(path);
        var created = File.GetCreationTimeUtc(path);
        var length = new FileInfo(path).Length;
        long changed;
        using (var handle = File.OpenHandle(path))
        {
            changed = FileChangeStamp.Read(handle);
        }

        // Edit only the event between the first and middle samples. Reproduce the
        // same NTFS timestamps deterministically, independently of clock granularity.
        using (var stream = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            stream.Position = Padding.Length;
            stream.Write(Encoding.UTF8.GetBytes(Count(tokens, tokens)));
            stream.Flush();
            var times = new BasicInfo { LastWriteTime = written.ToFileTimeUtc(), ChangeTime = changed };
            Assert.True(SetFileInformationByHandle(stream.SafeFileHandle, 0, in times, Marshal.SizeOf<BasicInfo>()));
        }
        Assert.Equal(length, new FileInfo(path).Length);
        Assert.Equal(created, File.GetCreationTimeUtc(path));
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        using (var handle = File.OpenHandle(path))
        {
            Assert.Equal(changed, FileChangeStamp.Read(handle));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint Attributes;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle file, int informationClass, in BasicInfo info, int bufferSize);

    [Fact]
    public void SameSizeEditsOutsideSampledBytesInvalidateTheNtfsChangeStamp()
    {
        var line = new string('x', 1024) + "\n";
        var path = Write(line + Count(10, 10) + new string('y', 8192) + "\n");
        var modified = File.GetLastWriteTimeUtc(path);
        LocalTokenUsageSource WithFixedRevision() => new(_home, TimeZoneInfo.Utc, CacheFile, _ => TestRevision);
        Assert.Equal(10, Tokens(WithFixedRevision()));
        var entry = Assert.Single(SavedEntries().Values);
        Assert.True(entry.Changed > 0);

        // Two fast writes can share an NTFS clock tick. Only retry the fixture write,
        // never the cache read. A later stamp must be the sole invalidation signal.
        var replacement = line + Count(13, 13) + new string('y', 8192) + "\n";
        Assert.True(SpinWait.SpinUntil(() =>
        {
            File.WriteAllText(path, replacement);
            File.SetLastWriteTimeUtc(path, modified);
            using var handle = File.OpenHandle(path);
            return FileChangeStamp.Read(handle) > entry.Changed;
        }, TimeSpan.FromSeconds(2)), "NTFS did not advance ChangeTime for the rewritten fixture.");

        Assert.Equal(13, Tokens(WithFixedRevision()));
        var updated = Assert.Single(SavedEntries().Values);
        Assert.True(updated.Changed > entry.Changed);
        Assert.Equal(entry.Length, updated.Length);
        Assert.Equal(entry.Created, updated.Created);
        Assert.Equal(entry.Written, updated.Written);
        Assert.Equal(entry.Sample, updated.Sample);
    }

    [Fact]
    public void CorruptAndLockedCachesFallBackToLogsWithoutExposingPrivateData()
    {
        var path = Write("""
            {"type":"response_item","payload":{"title":"private-title","content":"private-text","call_id":"private-call"}}
            """ + "\n" + Count(10, 10));
        File.WriteAllText(CacheFile, "{broken");
        Assert.Equal(10, Tokens(Open()));
        var saved = File.ReadAllBytes(CacheFile);
        var data = Encoding.UTF8.GetString(saved.AsSpan(SHA256.HashSizeInBytes));
        Assert.DoesNotContain("private-", data, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Path.GetFileName(_home), data, StringComparison.OrdinalIgnoreCase);

        File.AppendAllText(path, Count(17, 7));
        using (File.Open(CacheFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(17, Tokens(Open()));
        }
        Assert.Equal(saved, File.ReadAllBytes(CacheFile));
        Assert.Equal(17, Tokens(Open()));
    }

    private LocalTokenUsageSource Open(TimeZoneInfo? zone = null, string? home = null) =>
        new(home ?? _home, zone ?? TimeZoneInfo.Utc, cachePath: CacheFile);

    private Dictionary<string, LocalTokenUsageCache.Entry> SavedEntries()
    {
        var scope = LocalTokenUsageCache.ScopeFor(_home, TimeZoneInfo.Utc);
        var cache = new LocalTokenUsageCache(CacheFile);
        return Assert.IsType<LocalTokenUsageCache.Snapshot>(
            cache.Load(scope, Today.AddDays(1 - TokenActivitySummary.HistoryDays), Today)).Files;
    }

    private static IReadOnlyList<DailyTokenUsage> Read(LocalTokenUsageSource source) =>
        source.ReadRecent(Today.AddDays(1 - TokenActivitySummary.HistoryDays), Today, CancellationToken.None);

    private static long Tokens(LocalTokenUsageSource source) => Assert.Single(Read(source)).Tokens;

    private string Write(string contents)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_home, "sessions"));
        var path = Path.Combine(directory.FullName, "rollout-private-session.jsonl");
        File.WriteAllText(path, contents);
        return path;
    }

    private static string Count(int total, int last, string timestamp = "2026-12-08T18:00:00Z") =>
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
        }) + "\n";

    public void Dispose() => Directory.Delete(_home, recursive: true);
}
