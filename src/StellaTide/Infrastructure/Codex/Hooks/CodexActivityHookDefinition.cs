using System.Text.Json.Nodes;

namespace StellaTide.Infrastructure.Codex.Hooks;

internal static class CodexActivityHookDefinition
{
    public const string PermissionEvent = CodexHookDefinition.PermissionEvent;
    internal static CodexHookDefinition Current { get; } = new(
        CodexActivityHookBridge.Command,
        CodexActivityHookBridge.PermissionCommand,
        CodexActivityHookBridge.HookTimeoutSeconds);

    public static JsonObject CreateCurrentHandler(string eventName) => Current.CreateHandler(eventName);
}
