using System.Text.Json.Nodes;

namespace CodexUsageWidget.Infrastructure.Codex.Hooks;

internal static class CodexActivityHookDefinition
{
    private static readonly JsonObject CurrentHandler = new()
    {
        ["type"] = "command",
        ["command"] = CodexActivityHookBridge.Command,
        ["timeout"] = CodexActivityHookBridge.HookTimeoutSeconds
    };

    public static JsonObject CreateCurrentHandler() => CurrentHandler.DeepClone().AsObject();

    public static bool IsRecognized(JsonNode? handler) => JsonNode.DeepEquals(handler, CurrentHandler);
}
