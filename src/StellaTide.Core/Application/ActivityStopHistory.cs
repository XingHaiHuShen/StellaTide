namespace StellaTide.Application;

// The pipe and the rollout can each deliver an older Stop after the next
// result. Keep at most eight identities per session, including lookups in
// flight. All access is under the monitor's transition lock.
internal sealed class ActivityStopHistory
{
    private sealed class Candidate(TrackedTurn check, long priorTicks)
    {
        internal TrackedTurn Check { get; } = check;
        internal long PriorTicks { get; set; } = priorTicks;
        internal CodexTurnObservation? Confirmed { get; set; }
    }

    private readonly Dictionary<string, Queue<string>> _ended = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Session, string Turn), Candidate> _pending = [];

    internal IEnumerable<TrackedTurn> Pending => _pending.Values.Select(p => p.Check);
    internal IEnumerable<TrackedTurn> Unconfirmed => _pending.Values.Where(p => p.Confirmed is null).Select(p => p.Check);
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
        _pending[(stop.SessionId, stop.TurnId!)] = new(check, priorTicks);
    }

    internal void Expire(DateTimeOffset now)
    {
        foreach (var (key, value) in _pending)
        {
            if (value.Check.Expires <= now) _pending.Remove(key);
        }
    }

    internal void ObserveStart(string session, long ticks)
    {
        // A late rollout Start can predate a Stop already received by the hook.
        // Keep the time boundary even if that turn is read before the lookup returns.
        foreach (var (key, candidate) in _pending)
        {
            if (key.Session != session) continue;
            if (ticks <= 0 || ticks >= candidate.Check.Origin.TimestampTicks)
                _pending.Remove(key);
            else if (ticks > candidate.PriorTicks)
                candidate.PriorTicks = ticks;
        }
    }

    internal IEnumerable<(TrackedTurn Check, CodexTurnObservation Reply)> Deferred(string session)
    {
        foreach (var (key, candidate) in _pending)
        {
            if (key.Session == session && candidate.Confirmed is { } reply) yield return (candidate.Check, reply);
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

        // A Stop can refine the display time, but its arrival cannot establish
        // order for two results confirmed within the same second.
        var end = completed.UtcTicks;
        var cutoff = Math.Max(pending.PriorTicks, current?.StopCutoffTicks ?? 0);
        // A missing Stop for the previous turn still requires its own exact
        // check. Keep the verified reply until then, without repeating the RPC.
        if (end > cutoff && current is { Result: false, Pending: false })
        {
            pending.Confirmed = observation;
            return null;
        }
        _pending.Remove(key);
        if (end <= cutoff) return null;

        AdvanceCutoff(session, end);
        return end;
    }

    // An interrupted, read or superseded result can leave no visible turn
    // to guard against an older reply from the same session.
    internal void AdvanceCutoff(string session, long end)
    {
        foreach (var (other, candidate) in _pending)
        {
            if (other.Session == session && end > candidate.PriorTicks) candidate.PriorTicks = end;
        }
    }
}
