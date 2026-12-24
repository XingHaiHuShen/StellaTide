using StellaTide.Application;
using StellaTide.Localization;

namespace StellaTide.Views.ViewModels;

internal sealed record SessionDetailRow(string Title, string Source, string Status)
{
    public override string ToString() => $"{Title} | {Source} | {Status}";
}

internal sealed class SessionActivityDetails
{
    private sealed record Entry(int Number, CodexSessionActivity Session, DateTimeOffset Since);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private int _nextNumber;

    // Updates arrive even while the widget is hidden. Reordering a dot or moving it
    // into overflow must not restart its clock or give it another session's number.
    public void Update(IReadOnlyList<CodexSessionActivity> sessions, DateTimeOffset now)
    {
        var present = sessions.Select(s => s.SessionId).ToHashSet(StringComparer.Ordinal);
        foreach (var removed in _entries.Keys.Where(id => !present.Contains(id)).ToArray())
        {
            _entries.Remove(removed);
        }
        if (_entries.Count == 0)
        {
            _nextNumber = 0;
        }
        foreach (var session in sessions)
        {
            var previous = _entries.GetValueOrDefault(session.SessionId);
            if (previous?.Session != session)
            {
                // Only results carry their clock across restarts. A live state
                // starts when the widget first observes the transition.
                var since = session.Status is CodexTurnStatus.Completed or CodexTurnStatus.Failed &&
                    session.ResultAt is { } resultAt && resultAt < now ? resultAt : now;
                _entries[session.SessionId] = new(previous?.Number ?? ++_nextNumber, session, since);
            }
        }
    }

    public string FallbackLabel(string id) =>
        $"{Strings.Format("Activity_SessionNumber", _entries[id].Number)} | Codex | {StateLabel(_entries[id].Session.Status)}";

    public SessionDetailRow Describe(string id, CodexSessionMetadata? metadata, DateTimeOffset now)
    {
        var entry = _entries[id];
        var elapsed = now > entry.Since ? now - entry.Since : TimeSpan.Zero;
        var age = elapsed.TotalMinutes < 1 ? Strings.Format("Activity_Seconds", elapsed.Seconds)
            : elapsed.TotalHours < 1 ? Strings.Format("Activity_Minutes", elapsed.Minutes)
            : Strings.Format("Activity_HoursMinutes", (int)elapsed.TotalHours, elapsed.Minutes);
        var status = entry.Session.Status;
        var format = status is CodexTurnStatus.Completed or CodexTurnStatus.Failed
            ? "Activity_ResultAge" : "Activity_StateDuration";
        return new(metadata?.Title ?? Strings.Format("Activity_SessionNumber", entry.Number),
            metadata?.Source ?? "Codex", Strings.Format(format, StateLabel(status), age));
    }

    internal static string StateLabel(CodexTurnStatus status) => Strings.Get(status switch
    {
        CodexTurnStatus.Running => "Activity_Running",
        CodexTurnStatus.WaitingForApproval => "Activity_WaitingForApproval",
        CodexTurnStatus.WaitingForAnswer => "Activity_WaitingForAnswer",
        CodexTurnStatus.Completed => "Activity_Completed",
        CodexTurnStatus.Failed => "Activity_Failed",
        _ => "Activity_Unconfirmed"
    });
}
