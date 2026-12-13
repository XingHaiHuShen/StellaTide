using System.Text.Json.Nodes;

namespace StellaTide.Infrastructure.Codex.Hooks;

internal static class CodexActivityHookDefinition
{
    public const string PermissionEvent = "PermissionRequest";
    private static readonly JsonObject LifecycleHandler = Handler(CodexActivityHookBridge.Command);
    private static readonly JsonObject PermissionHandler = Handler(CodexActivityHookBridge.PermissionCommand);

    private static JsonObject Handler(string command) => new()
    {
        ["type"] = "command",
        ["command"] = command,
        ["timeout"] = CodexActivityHookBridge.HookTimeoutSeconds
    };

    private static JsonObject ExpectedHandler(string eventName) =>
        eventName == PermissionEvent ? PermissionHandler : LifecycleHandler;

    public static JsonObject CreateCurrentHandler(string eventName) =>
        ExpectedHandler(eventName).DeepClone().AsObject();

    public static bool IsRecognized(string eventName, JsonNode? handler) =>
        JsonNode.DeepEquals(handler, ExpectedHandler(eventName));
}
