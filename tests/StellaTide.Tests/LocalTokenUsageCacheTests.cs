using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StellaTide.Domain;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Windows;

namespace StellaTide.Tests;

public sealed class LocalTokenUsageCacheTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 9);
    private readonly string _home = Directory.CreateTempSubdirectory("StellaTide.Tests.TokenCache.").FullName;
    private string CacheFile => Path.Combine(_home, "token-activity.cache");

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

        var cold = Open();
        Assert.Equal(10, Tokens(cold));
        Assert.Equal(17, Tokens(cold));
        File.SetLastWriteTimeUtc(CacheFile, DateTime.UtcNow.AddMinutes(-1));
        var saved = File.GetLastWriteTimeUtc(CacheFile);
        var restored = Open();
        Assert.Equal(17, Tokens(restored));
        Assert.Equal(saved, File.GetLastWriteTimeUtc(CacheFile));

        File.AppendAllText(path, Count(23, 6));
        Assert.Equal(23, Tokens(restored));
        File.AppendAllText(path, Count(26, 3) + Count(26, 3));
        Assert.Equal(26, Tokens(Open()));

        // Even the same file and timestamps belong to a different index under a new CODEX_HOME.
        var other = Path.Combine(_home, "other");
        var sessions = Directory.CreateDirectory(Path.Combine(other, "sessions"));
        File.Move(path, Path.Combine(sessions.FullName, Path.GetFileName(path)));
        Assert.Equal(10, Tokens(Open(home: other)));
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
    public void SameSizeEditsOutsideSampledBytesInvalidateTheNtfsChangeStamp()
    {
        var line = new string('x', 1024) + "\n";
        var path = Write(line + Count(10, 10) + new string('y', 8192) + "\n");
        var modified = File.GetLastWriteTimeUtc(path);
        Assert.Equal(10, Tokens(Open()));

        var scope = LocalTokenUsageCache.ScopeFor(_home, TimeZoneInfo.Utc);
        var cache = new LocalTokenUsageCache(CacheFile);
        LocalTokenUsageCache.Entry ReadEntry()
        {
            var saved = Assert.IsType<LocalTokenUsageCache.Snapshot>(
                cache.Load(scope, Today.AddDays(1 - TokenActivitySummary.HistoryDays), Today));
            return Assert.Single(saved.Files.Values);
        }

        var entry = ReadEntry();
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

        Assert.Equal(13, Tokens(Open()));
        var updated = ReadEntry();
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
