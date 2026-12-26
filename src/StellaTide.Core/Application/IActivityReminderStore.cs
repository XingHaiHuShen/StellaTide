namespace StellaTide.Application;

public sealed record ActivityReminder(string SessionId, string TurnId, CodexTurnStatus Status, long TimestampTicks);

internal enum ReminderReadStatus { Loaded, Missing, Invalid, Unavailable, Rejected }

internal readonly record struct ReminderSnapshot(ReminderReadStatus Status, IReadOnlyList<ActivityReminder> Reminders);

public interface IActivityReminderStore
{
    IReadOnlyList<ActivityReminder> Load();

    void Save(IReadOnlyList<ActivityReminder> reminders);

    // A temporarily inaccessible snapshot must not be treated as an empty one.
    internal ReminderSnapshot ReadSnapshot() => new(ReminderReadStatus.Loaded, Load());

    internal bool TrySave(IReadOnlyList<ActivityReminder> reminders)
    {
        Save(reminders);
        return true;
    }
}
