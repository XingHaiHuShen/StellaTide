using System.IO;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

public sealed class ActivityBridgeReaderTests : IDisposable
{
    private const string Session = "11111111-1111-4111-8111-111111111111";
    private const string Turn = "22222222-2222-4222-8222-222222222222";
    private const string Digest = "c329b1ed2b98e7eef1c169f1d6db83561610ff03be802fe56b032e22237b85d0";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("StellaTide.Tests.Bridge.");
    private readonly Clock _clock = new();
    private readonly ActivityBridgeReader _reader;
    private string SnapshotPath => Path.Combine(_directory.FullName, "0123456789abcdef.json");

    public ActivityBridgeReaderTests() => _reader = new(_directory.FullName, _clock);
    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; } = 1800000000000;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Now);
    }

    private string Snapshot(bool approval = false, bool question = true, long ended = 0) =>
        JsonSerializer.Serialize(new
        {
            version = 1, updatedAt = _clock.Now, receipts = new[] { Digest },
            waits = new[] { new { threadId = Session, turnId = Turn, approval, question, approvalEndedAt = ended } }
        });

    [Fact]
    public void ExactReceiptMatchesTheNodeWriterAndOutlivesTheHeartbeat()
    {
        File.WriteAllText(SnapshotPath, Snapshot(ended: _clock.Now - 100));
        var first = _reader.Read();
        Assert.Equal(Digest, ActivityBridgeReader.Key(Session, Turn, CodexTurnStatus.Completed));
        Assert.True(first.WasRead(Session, Turn, CodexTurnStatus.Completed));
        Assert.False(first.WasRead(Session, Turn, CodexTurnStatus.Failed));
        Assert.False(first.WasRead(Session, Turn, CodexTurnStatus.Running));
        Assert.False(first.WasRead(Turn, Session, CodexTurnStatus.Completed));
        var wait = Assert.Single(first.Interactions);
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, wait.Wait);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(_clock.Now - 100).UtcTicks, wait.ApprovalSettledTicks);
        _clock.Now += 8000;
        var expired = _reader.Read();
        Assert.Empty(expired.Interactions);
        Assert.True(expired.WasRead(Session, Turn, CodexTurnStatus.Completed));
    }

    [Fact]
    public void UnavailableOrCorruptCompanionsCannotAcknowledgeResults()
    {
        Assert.Same(ActivityBridgeSnapshot.Empty, _reader.Read());
        var json = Snapshot();
        File.WriteAllText(Path.Combine(_directory.FullName, "unrelated.json"), json);
        foreach (var content in new[] { "{", new string(' ', 65536) + json,
            json.Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal),
            json.Replace("\"waits\":[", "\"waits\":[false,", StringComparison.Ordinal),
            json.Replace(Digest, "invalid", StringComparison.Ordinal).Replace(Turn, "../bad", StringComparison.Ordinal) })
        {
            File.WriteAllText(SnapshotPath, content);
            var snapshot = _reader.Read();
            Assert.Empty(snapshot.Interactions);
            Assert.False(snapshot.WasRead(Session, Turn, CodexTurnStatus.Completed));
        }
        File.WriteAllText(SnapshotPath, json);
        _clock.Now -= 30_000;
        Assert.Same(ActivityBridgeSnapshot.Empty, _reader.Read());
    }

    [Fact]
    public void PollingReusesAnUnchangedReceiptSetAndReplacesItWhenFilesChange()
    {
        File.WriteAllText(SnapshotPath, Snapshot());
        _clock.Now += 9000;
        var first = _reader.Read();
        _clock.Now += 500;
        Assert.Same(first, _reader.Read());

        var other = Path.Combine(_directory.FullName, "fedcba9876543210.json");
        File.WriteAllText(other, Snapshot(approval: true));
        Assert.True(Assert.Single(_reader.Read().Interactions).Approval);
        File.Delete(other);
        Assert.Empty(_reader.Read().Interactions);
        File.WriteAllText(SnapshotPath, Snapshot().Replace(Digest, "invalid", StringComparison.Ordinal));
        Assert.False(_reader.Read().WasRead(Session, Turn, CodexTurnStatus.Completed));
        Assert.True(first.WasRead(Session, Turn, CodexTurnStatus.Completed));
        File.Delete(SnapshotPath);
        Assert.Same(ActivityBridgeSnapshot.Empty, _reader.Read());
    }

    [Fact]
    public void SameFileBecomesValidAndExpiresInStagesEvenIfTheClockMovesBack()
    {
        var created = _clock.Now;
        File.WriteAllText(SnapshotPath, Snapshot(ended: created - 2000));
        _clock.Now = created - 1001;
        Assert.Same(ActivityBridgeSnapshot.Empty, _reader.Read());
        _clock.Now++;
        var active = _reader.Read();
        Assert.NotEqual(0, Assert.Single(active.Interactions).ApprovalSettledTicks);
        _clock.Now = created + 5999;
        Assert.Same(active, _reader.Read());
        _clock.Now++;
        var withoutSettlement = _reader.Read();
        Assert.Equal(0, Assert.Single(withoutSettlement.Interactions).ApprovalSettledTicks);
        _clock.Now = created + 8000;
        Assert.Empty(_reader.Read().Interactions);
        _clock.Now = created;
        Assert.NotEqual(0, Assert.Single(_reader.Read().Interactions).ApprovalSettledTicks);
        _clock.Now = created - 1001;
        Assert.Same(ActivityBridgeSnapshot.Empty, _reader.Read());
    }

    [Fact]
    public void EphemeralActivityExpiresWithoutDroppingReceiptsOrTreatingOldWaitsAsLive()
    {
        var sample = Snapshot(question: false);
        var live = sample.Replace("\"approval\":false", "\"approval\":false,\"sideChat\":true,\"actionRequired\":true",
            StringComparison.Ordinal);
        File.WriteAllText(SnapshotPath, live);
        var pending = Assert.Single(_reader.Read().Interactions);
        Assert.True(pending.SideChat);
        Assert.Equal(CodexTurnStatus.WaitingForAction, pending.Wait);
        Assert.Equal(_clock.GetUtcNow().UtcTicks, pending.SampleTicks);
        _clock.Now += 7999;
        Assert.True(Assert.Single(_reader.Read().Interactions).ActionRequired);
        _clock.Now++;
        var expired = _reader.Read();
        Assert.Empty(expired.Interactions);
        Assert.True(expired.WasRead(Session, Turn, CodexTurnStatus.Completed));

        _clock.Now -= 8000;
        foreach (var text in new[] { sample, live.Replace("\"sideChat\":true", "\"sideChat\":\"true\"", StringComparison.Ordinal) })
        {
            File.WriteAllText(SnapshotPath, text);
            var snapshot = _reader.Read();
            Assert.True(snapshot.WasRead(Session, Turn, CodexTurnStatus.Completed));
            var ordinary = Assert.Single(snapshot.Interactions);
            Assert.False(ordinary.SideChat);
            Assert.False(ordinary.ActionRequired);
            Assert.Null(ordinary.Wait);
        }
    }

    [Fact]
    public void ALongOverlapKeepsTheRequestBoundaryOnlyForTheFreshSideHeartbeat()
    {
        var cutoff = _clock.Now - 12_000;
        var live = Snapshot(ended: cutoff).Replace("\"approval\":false",
            "\"approval\":false,\"sideChat\":true,\"actionRequired\":true", StringComparison.Ordinal);
        File.WriteAllText(SnapshotPath, live);
        var item = Assert.Single(_reader.Read().Interactions);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(cutoff).UtcTicks, item.ApprovalSettledTicks);
        _clock.Now += 8000;
        Assert.Empty(_reader.Read().Interactions);
        File.WriteAllText(SnapshotPath, Snapshot(ended: cutoff));
        Assert.Equal(0, Assert.Single(_reader.Read().Interactions).ApprovalSettledTicks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyTheNewestSideSampleDescribesTheCurrentRequest(bool writeNewFirst)
    {
        var other = Path.Combine(_directory.FullName, "fedcba9876543210.json");
        var earlier = Snapshot().Replace("\"approval\":false",
            "\"approval\":false,\"sideChat\":true,\"actionRequired\":true", StringComparison.Ordinal);
        _clock.Now += 2000;
        var newer = Snapshot(question: false).Replace("\"approval\":false",
            "\"approval\":false,\"sideChat\":true", StringComparison.Ordinal);
        File.WriteAllText(SnapshotPath, writeNewFirst ? newer : earlier);
        File.WriteAllText(other, writeNewFirst ? earlier : newer);
        var item = Assert.Single(_reader.Read().Interactions);
        Assert.True(item.SideChat);
        Assert.Null(item.Wait);
        Assert.Equal(_clock.GetUtcNow().UtcTicks, item.SampleTicks);
    }

    [Fact]
    public void DifferentVaultsCanReportTheSameTurnWithoutDuplicatingIt()
    {
        File.WriteAllText(SnapshotPath, Snapshot(approval: true, question: false));
        _clock.Now += 2000;
        File.WriteAllText(Path.Combine(_directory.FullName, "fedcba9876543210.json"), Snapshot());
        var first = _reader.Read();
        var merged = Assert.Single(first.Interactions);
        Assert.True(merged.Approval);
        Assert.True(merged.Question);
        Assert.Equal(CodexTurnStatus.WaitingForApproval, merged.Wait);

        _clock.Now += 5999;
        Assert.Same(first, _reader.Read());
        _clock.Now++;
        Assert.Equal(CodexTurnStatus.WaitingForAnswer, Assert.Single(_reader.Read().Interactions).Wait);
        _clock.Now += 2000;
        Assert.Empty(_reader.Read().Interactions);
        Assert.True(_reader.Read().WasRead(Session, Turn, CodexTurnStatus.Completed));
        Assert.True(Assert.Single(first.Interactions).Approval);
    }
}
