namespace StellaTide.Application;

// A stop can mean interruption. Keep the identity briefly for an exact lookup
// without reporting a running turn or success during confirmation.
internal sealed record TrackedTurn(
    CodexActivitySignal Origin, long Order, CodexTurnStatus Status, bool Observed,
    bool FromHook, DateTimeOffset? Expires = null, bool Corroborated = false,
    int Misses = 0, DateTimeOffset? RetryAt = null, long ProgressTicks = 0, long? ApprovalTicks = null,
    long BatchCompletedTicks = 0, bool QuestionsPending = false, DateTimeOffset? ResultAt = null)
{
    public bool Result => Status is CodexTurnStatus.Completed or CodexTurnStatus.Failed;
    public bool Pending => Expires is not null;
    public bool Active => !Result && !Pending && RetryAt is null;
    public CodexSessionActivity? Display => Pending || RetryAt is not null || Result && !Observed
        ? null : new(Origin.SessionId, Origin.TurnId!, Status, ResultAt);

    // A delayed Stop orders events within its own turn. Without a Start, use
    // the confirmed end, not the delivery time, to compare another turn's Start.
    public long TurnOrderTicks => (Pending || Result) && Origin.Kind == CodexActivitySignalKind.TurnStarted &&
        Origin.TimestampTicks > 0 ? Origin.TimestampTicks : ResultAt?.UtcTicks ?? ProgressTicks;

    internal long StopCutoffTicks => Pending ? TurnOrderTicks : ResultAt?.UtcTicks ?? ProgressTicks;

    internal TrackedTurn AfterProgress(CodexActivitySignal signal, bool fromHook, bool live)
    {
        if (Pending || Result) return this;
        // The Windows source checks this exact hook timestamp before acknowledging.
        var useHook = fromHook && signal.Kind == CodexActivitySignalKind.TurnStarted && (!FromHook ||
            Origin.Kind != CodexActivitySignalKind.TurnStarted || signal.TimestampTicks > Origin.TimestampTicks);
        if (!useHook && !live && !signal.QuestionsPending.HasValue) return this;

        // Permission hooks have no tool ID. Another tool finishing in parallel
        // says nothing about the outstanding approval.
        var approval = ApprovalTicks;
        if (signal.Kind == CodexActivitySignalKind.PermissionRequested &&
            (signal.TimestampTicks > BatchCompletedTicks || signal.TimestampTicks == 0))
            approval = Math.Max(approval ?? 0, signal.TimestampTicks);
        return this with
        {
            Origin = useHook ? signal : Origin,
            FromHook = FromHook || useHook,
            Status = approval is not null ? CodexTurnStatus.WaitingForApproval :
                live ? CodexTurnStatus.Running : Status,
            ApprovalTicks = approval,
            QuestionsPending = signal.QuestionsPending ?? QuestionsPending,
            Observed = Observed || live,
            Corroborated = Corroborated || !fromHook,
            ProgressTicks = Math.Max(signal.TimestampTicks, ProgressTicks),
            Misses = 0,
            RetryAt = null
        };
    }

    internal TrackedTurn AwaitResult(CodexActivitySignal signal, bool live, DateTimeOffset deadline) => this with
    {
        Status = CodexTurnStatus.Unknown,
        Observed = Observed || live,
        Expires = deadline,
        ProgressTicks = Math.Max(ProgressTicks, signal.TimestampTicks),
        ApprovalTicks = null,
        QuestionsPending = false,
        RetryAt = null
    };

    // null retires the turn without a reminder. Only the monitor owns receipts,
    // acknowledgement of hook files and publication of the resulting state.
    internal TrackedTurn? AfterObservation(CodexTurnObservation observation, DateTimeOffset now,
        bool failed, bool bridgeWait)
    {
        var status = observation.Status;
        if (status is CodexTurnStatus.Completed or CodexTurnStatus.Failed)
        {
            return Observed && !observation.Superseded ? AsResult(observation, now) : null;
        }
        if (status == CodexTurnStatus.Interrupted) return null;

        // A separate app-server can report inProgress or notLoaded throughout
        // an approval. Neither a poll nor a transient error can undo a Stop.
        if (ApprovalTicks is not null || Pending) return this;
        if (status == CodexTurnStatus.NotLoaded)
        {
            if (Corroborated) return this;
            return this with
            {
                Status = CodexTurnStatus.Unknown, Misses = Misses + 1,
                RetryAt = !Observed || Misses >= 2 ? now.AddMinutes(1) : null
            };
        }
        if (status == CodexTurnStatus.Unknown && observation.Superseded && FromHook && !Observed &&
            Origin is { Recovered: true, Kind: CodexActivitySignalKind.TurnStarted } &&
            !QuestionsPending && !bridgeWait)
        {
            return null;
        }

        var running = status == CodexTurnStatus.Running;
        if (!running && !failed && Misses == 0) return this;
        return this with
        {
            Status = status, Observed = Observed || running, Corroborated = Corroborated || running,
            Misses = 0, RetryAt = null
        };
    }

    internal TrackedTurn AsResult(CodexTurnObservation observation, DateTimeOffset now)
    {
        // Codex reports whole seconds. Preserve finer Stop precision only in
        // the confirmed second. An earlier progress event may be the Start.
        var end = observation.CompletedAt;
        if (Pending && end.HasValue && ProgressTicks - end.Value.UtcTicks is >= 0 and < TimeSpan.TicksPerSecond)
        {
            end = new DateTimeOffset(ProgressTicks, TimeSpan.Zero);
        }
        return this with
        {
            Status = observation.Status, ResultAt = end, Expires = null, ApprovalTicks = null,
            QuestionsPending = false, RetryAt = null, Misses = 0,
            ProgressTicks = ProgressTicks > 0 ? ProgressTicks : now.UtcTicks
        };
    }
}
