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

    private readonly record struct Stop(string Turn, bool Confirmed, long? Permission);
    private readonly Dictionary<string, List<Stop>> _ended = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Session, string Turn), Candidate> _pending = [];

    internal IEnumerable<TrackedTurn> Pending => _pending.Values.Select(p => p.Check);
    internal IEnumerable<TrackedTurn> Unconfirmed => _pending.Values.Where(p => p.Confirmed is null).Select(p => p.Check);
    internal bool HasPending => _pending.Count != 0;

    private Stop? Find(string session, string turn)
    {
        if (_ended.TryGetValue(session, out var ended))
        {
            foreach (var entry in ended)
                if (entry.Turn == turn) return entry;
        }
        return null;
    }

    // An early hook Stop can be superseded by a live side chat. A verified
    // terminal result remains final even after its reminder has been read.
    internal bool Ended(string session, string turn, bool confirmedOnly = false) =>
        Find(session, turn) is { } stop && (!confirmedOnly || stop.Confirmed);

    // A Stop can reach the pipe before Bridge identifies an ephemeral fork.
    // Cancelling just this lookup also invalidates an in-flight response.
    internal bool CancelCheck(string session, string turn, out long? permission)
    {
        permission = Find(session, turn)?.Permission;
        return _pending.Remove((session, turn));
    }

    internal void Remember(string session, string turn, bool confirmed = false, long? permission = null)
    {
        if (!_ended.TryGetValue(session, out var ended)) _ended[session] = ended = [];
        for (var i = 0; i < ended.Count; ++i)
        {
            var prior = ended[i];
            if (prior.Turn != turn) continue;
            if (confirmed) ended[i] = new(turn, true, null);
            else if (!prior.Confirmed && permission > (prior.Permission ?? 0))
                ended[i] = prior with { Permission = permission };
            return;
        }
        if (ended.Count == 8)
        {
            _pending.Remove((session, ended[0].Turn));
            ended.RemoveAt(0);
        }
        ended.Add(new(turn, confirmed, permission));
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
        Remember(session, check.Origin.TurnId!, confirmed: true);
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
