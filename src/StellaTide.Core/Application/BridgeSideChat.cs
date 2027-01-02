namespace StellaTide.Application;

// Ephemeral forks have no history for another app-server to validate. Only
// an exact, live Bridge binding owns this turn. A hook can identify a pending
// approval but its Stop is not authoritative while the fork is still working.
internal sealed class BridgeSideChat(long firstSampleTicks)
{
    private long? _approvalTicks;
    private long _idleThrough;

    internal CodexActivitySignal? SavedStart { get; private set; }

    // A heartbeat proves the turn was already live at this point. Refreshes
    // must not move that boundary past a newer Start awaiting its own sample.
    internal bool PredatesFirstSample(long ticks) => ticks > 0 && ticks < firstSampleTicks;

    internal void ObserveHook(CodexActivitySignal signal)
    {
        if (signal.Kind == CodexActivitySignalKind.TurnStarted &&
            (SavedStart is null || signal.TimestampTicks > SavedStart.TimestampTicks))
            SavedStart = signal;
        if (signal.Kind == CodexActivitySignalKind.PermissionRequested &&
            (signal.TimestampTicks == 0 || signal.TimestampTicks >= _idleThrough))
            _approvalTicks = Math.Max(_approvalTicks ?? 0, signal.TimestampTicks);
    }

    internal void Update(BridgeInteraction live, TrackedTurn? existing = null, long? permission = null)
    {
        if (existing is { FromHook: true, Origin.Kind: CodexActivitySignalKind.TurnStarted })
            ObserveHook(existing.Origin);
        if ((existing?.ApprovalTicks ?? permission) is { } approval) _approvalTicks = approval;

        // Side prompts are private to Claudian. A later sample with no native
        // request left also settles an approval missed by the general event bus.
        if (!live.ActionRequired && !live.Approval)
            _idleThrough = Math.Max(_idleThrough, live.SampleTicks);
        _idleThrough = Math.Max(_idleThrough, live.ApprovalSettledTicks);
        if (_approvalTicks < _idleThrough) _approvalTicks = null;
    }

    internal CodexSessionActivity Display(BridgeInteraction live) =>
        new(live.SessionId, live.TurnId, _approvalTicks.HasValue
            ? CodexTurnStatus.WaitingForApproval : live.Wait ?? CodexTurnStatus.Running, SideChat: true);
}
