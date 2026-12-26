namespace StellaTide.Application;

// The pipe and the rollout can each deliver an older Stop after the next
// result. Keep at most eight identities per session, including lookups in
// flight. All access is under the monitor's transition lock.
internal sealed class ActivityStopHistory
{
    private readonly Dictionary<string, Queue<string>> _ended = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Session, string Turn), (TrackedTurn Check, long PriorTicks)> _pending = [];

    internal IEnumerable<TrackedTurn> Pending => _pending.Values.Select(p => p.Check);
    internal bool HasPending => _pending.Count != 0;

    internal bool Ended(string session, string turn) =>
        _ended.TryGetValue(session, out var ended) && ended.Contains(turn);

    internal void Remember(string session, string turn)
    {
        if (!_ended.TryGetValue(session, out var ended)) _ended[session] = ended = new();
        if (ended.Contains(turn)) return;
        ended.Enqueue(turn);
        if (ended.Count > 8) _pending.Remove((session, ended.Dequeue()));
    }

    internal void Track(TrackedTurn check, long priorTicks)
    {
        var stop = check.Origin;
        Remember(stop.SessionId, stop.TurnId!);
        _pending[(stop.SessionId, stop.TurnId!)] = (check, priorTicks);
    }

    internal void Expire(DateTimeOffset now)
    {
        foreach (var (key, value) in _pending)
        {
            if (value.Check.Expires <= now) _pending.Remove(key);
        }
    }

    internal void CancelChecks(string session)
    {
        // Protect the next turn even if it finishes and is read before the reply.
        foreach (var key in _pending.Keys)
        {
            if (key.Session == session) _pending.Remove(key);
        }
    }

    internal long? ConfirmEnd(TrackedTurn check, CodexTurnObservation observation, TrackedTurn? current, DateTimeOffset now)
    {
        var session = check.Origin.SessionId;
        var key = (session, check.Origin.TurnId!);
        if (!_pending.TryGetValue(key, out var pending) || !ReferenceEquals(pending.Check, check)) return null;
        if (check.Expires <= now)
        {
            _pending.Remove(key);
            return null;
        }
        if (observation.Status is not (CodexTurnStatus.Completed or CodexTurnStatus.Failed or CodexTurnStatus.Interrupted)
            || observation.CompletedAt is not { } completed || completed <= DateTimeOffset.UnixEpoch) return null;

        _pending.Remove(key);
        // A Stop can refine the display time, but its arrival cannot establish
        // order for two results confirmed within the same second.
        var end = completed.UtcTicks;
        var cutoff = Math.Max(pending.PriorTicks, current?.StopCutoffTicks ?? 0);
        if (current is { Result: false, Pending: false } || end <= cutoff) return null;

        // A later Start can suppress this result, but its confirmed end still
        // retires earlier reminders and blocks slower responses.
        foreach (var (other, candidate) in _pending)
        {
            if (other.Session == session && end > candidate.PriorTicks)
                _pending[other] = (candidate.Check, end);
        }
        return end;
    }
}
