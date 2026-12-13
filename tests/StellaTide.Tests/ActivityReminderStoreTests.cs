using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

public sealed class ActivityReminderStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("StellaTide.Tests.Reminders.");
    private readonly ActivityReminder _result = new("session-a", "turn_1", CodexTurnStatus.Completed, 42);
    private string StatePath => Path.Combine(_root.FullName, "data", "activity-reminders.json");

    [Fact]
    public void RestartRestoresOnlyLatestResultsAndClearingReplacesTheSnapshot()
    {
        var store = new ActivityReminderStore(StatePath);
        Assert.Empty(store.Load());
        var newer = _result with { TurnId = "next", Status = CodexTurnStatus.Failed, TimestampTicks = 43 };
        var other = _result with { SessionId = "other" };
        store.Save([newer, other, _result]);

        var restarted = new ActivityReminderStore(StatePath);
        Assert.Equal([newer, other], restarted.Load());
        using var document = JsonDocument.Parse(File.ReadAllText(StatePath));
        Assert.Equal(2, document.RootElement.GetArrayLength());
        Assert.All(document.RootElement.EnumerateArray(), item =>
            Assert.Equal(["SessionId", "TurnId", "Status", "TimestampTicks"],
                item.EnumerateObject().Select(property => property.Name)));

        restarted.Save([]);
        Assert.Equal("[]", File.ReadAllText(StatePath));
        Assert.Empty(new ActivityReminderStore(StatePath).Load());
    }

    [Fact]
    public void MalformedIdentifiersTimestampsAndNonResultsAreNeverSavedOrRestored()
    {
        var store = new ActivityReminderStore(StatePath);
        ActivityReminder[] items =
        [
            null!, _result, _result with { SessionId = "not an identifier" },
            _result with { TurnId = "" }, _result with { TurnId = new string('a', 257) },
            _result with { TurnId = "invalid/path" }, _result with { TimestampTicks = long.MaxValue },
            _result with { SessionId = "missing", TimestampTicks = 0 },
            _result with { Status = CodexTurnStatus.Running }, _result with { Status = CodexTurnStatus.Interrupted },
            _result with { Status = CodexTurnStatus.WaitingForApproval }, _result with { Status = (CodexTurnStatus)99 }
        ];

        store.Save(items);
        var written = JsonSerializer.Deserialize<ActivityReminder[]>(File.ReadAllText(StatePath));
        Assert.Equal(_result, Assert.Single(written!));
        File.WriteAllText(StatePath, JsonSerializer.Serialize(items));
        Assert.Equal(_result, Assert.Single(store.Load()));
    }

    [Fact]
    public void CorruptOversizedAndLockedFilesAreSafeAndFailedReplacementKeepsThePreviousSnapshot()
    {
        var store = new ActivityReminderStore(StatePath);
        store.Save([_result]);
        using (File.Open(StatePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Empty(store.Load());
            store.Save([]);
        }

        Assert.Equal(_result, Assert.Single(store.Load()));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(StatePath)!, "*.tmp"));
        var oversized = new string(' ', 1024 * 1024) + JsonSerializer.Serialize(new[] { _result });
        foreach (var invalid in new[] { "{", "null", "[{}]", oversized })
        {
            File.WriteAllText(StatePath, invalid);
            Assert.Empty(store.Load());
        }
    }

    [Fact]
    public void FileAndParentDirectoryLinksAreNotReadOrWritten()
    {
        new ActivityReminderStore(StatePath).Save([_result]);
        var link = Path.Combine(_root.FullName, "linked.json");
        var linkedDirectory = Path.Combine(_root.FullName, "linked");
        try
        {
            File.CreateSymbolicLink(link, StatePath);
            Directory.CreateSymbolicLink(linkedDirectory, Path.GetDirectoryName(StatePath)!);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || (ex.HResult & 0xffff) == 1314)
        {
            // Unprivileged symbolic links may require Windows Developer Mode.
            return;
        }

        foreach (var path in new[] { link, Path.Combine(linkedDirectory, Path.GetFileName(StatePath)) })
        {
            var store = new ActivityReminderStore(path);
            Assert.Empty(store.Load());
            store.Save([]);
        }
        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Equal(_result, Assert.Single(new ActivityReminderStore(StatePath).Load()));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
