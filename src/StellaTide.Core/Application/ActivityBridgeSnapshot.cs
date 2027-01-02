namespace StellaTide.Application;

public sealed record BridgeInteraction(
    string SessionId, string TurnId, bool Approval, bool Question, long ApprovalSettledTicks = 0,
    bool SideChat = false, bool ActionRequired = false, long SampleTicks = 0)
{
    public CodexTurnStatus? Wait => Approval ? CodexTurnStatus.WaitingForApproval :
        Question ? CodexTurnStatus.WaitingForAnswer :
        SideChat && ActionRequired ? CodexTurnStatus.WaitingForAction : null;
}

// A companion can acknowledge only a specific result. Its transient interaction
// state never changes the provider's history or authorizes a tool.
public sealed record ActivityBridgeSnapshot(
    IReadOnlyList<BridgeInteraction> Interactions,
    Func<string, string, CodexTurnStatus, bool> WasRead)
{
    public static ActivityBridgeSnapshot Empty { get; } = new([], (_, _, _) => false);
}
