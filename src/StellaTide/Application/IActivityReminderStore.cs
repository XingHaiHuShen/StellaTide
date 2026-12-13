namespace StellaTide.Application;

public sealed record ActivityReminder(string SessionId, string TurnId, CodexTurnStatus Status, long TimestampTicks);

public interface IActivityReminderStore
{
    IReadOnlyList<ActivityReminder> Load();

    void Save(IReadOnlyList<ActivityReminder> reminders);
}
