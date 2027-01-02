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
                // Identifying an existing hook turn as a side chat changes its label only.
                if (previous is not null && previous.Session.TurnId == session.TurnId &&
                    previous.Session.Status == session.Status && previous.Session.ResultAt == session.ResultAt)
                    since = previous.Since;
                _entries[session.SessionId] = new(previous?.Number ?? ++_nextNumber, session, since);
            }
        }
    }

    public string FallbackLabel(string id)
    {
        var entry = _entries[id];
        var (title, source) = Label(entry, null);
        return $"{title} | {source} | {StateLabel(entry.Session.Status)}";
    }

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
        var (title, source) = Label(entry, metadata);
        return new(title, source, Strings.Format(format, StateLabel(status), age));
    }

    private static (string Title, string Source) Label(Entry entry, CodexSessionMetadata? metadata)
    {
        if (entry.Session.SideChat)
        {
            // Keep siblings distinguishable even when the parent's name wraps.
            var number = Strings.Format("Activity_SideChatNumber", entry.Number);
            var title = metadata is { Source: "Claudian", Title: { Length: > 0 } parent }
                ? $"{number} · {parent}" : number;
            return (title, "Claudian");
        }
        return (metadata?.Title ?? Strings.Format("Activity_SessionNumber", entry.Number),
            metadata?.Source ?? "Codex");
    }

    internal static string StateLabel(CodexTurnStatus status) => Strings.Get(status switch
    {
        CodexTurnStatus.Running => "Activity_Running",
        CodexTurnStatus.WaitingForApproval => "Activity_WaitingForApproval",
        CodexTurnStatus.WaitingForAnswer => "Activity_WaitingForAnswer",
        CodexTurnStatus.WaitingForAction => "Activity_WaitingForAction",
        CodexTurnStatus.Completed => "Activity_Completed",
        CodexTurnStatus.Failed => "Activity_Failed",
        _ => "Activity_Unconfirmed"
    });
}
