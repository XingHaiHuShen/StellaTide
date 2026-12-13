namespace StellaTide.Infrastructure.Codex;

// Scoped to one rollout and turn. An async call's tool output only acknowledges
// delivery. Each of its questions needs a separate, matching user receipt.
internal sealed class LocalQuestionState
{
    private const int MaximumCalls = 128;
    private readonly Dictionary<string, (bool Sync, uint Remaining)> _calls = new(StringComparer.Ordinal);

    public bool Pending => _calls.Values.Any(call => call.Remaining != 0);
    public bool HasSyncCall => _calls.Values.Any(call => call.Sync && call.Remaining != 0);

    public bool Apply(IReadOnlyList<LocalQuestionMarker> markers)
    {
        var changed = false;
        foreach (var marker in markers)
        {
            var sync = marker.Kind is LocalQuestionKind.SyncAsked or LocalQuestionKind.SyncAnswered;
            if (marker.Kind is LocalQuestionKind.SyncAsked or LocalQuestionKind.AsyncAsked)
            {
                // Keep settled IDs for duplicate events, but never evict an open call.
                if (_calls.ContainsKey(marker.CallId))
                {
                    continue;
                }
                if (_calls.Count >= MaximumCalls)
                {
                    var settled = _calls.FirstOrDefault(pair => pair.Value.Remaining == 0).Key;
                    if (settled is null)
                    {
                        continue;
                    }
                    _calls.Remove(settled);
                }
                var count = sync ? 1 : marker.IndexOrCount;
                _calls.Add(marker.CallId, (sync, uint.MaxValue >> (32 - count)));
                changed = true;
            }
            else if (_calls.TryGetValue(marker.CallId, out var call) && call.Sync == sync)
            {
                var remaining = sync || marker.IndexOrCount == -1
                    ? 0 : call.Remaining & ~(1u << marker.IndexOrCount);
                if (remaining != call.Remaining)
                {
                    _calls[marker.CallId] = (sync, remaining);
                    changed = true;
                }
            }
        }
        return changed;
    }
}
