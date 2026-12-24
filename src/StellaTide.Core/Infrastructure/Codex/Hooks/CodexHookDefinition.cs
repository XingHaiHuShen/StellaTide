using System.Text.Json.Nodes;

namespace StellaTide.Infrastructure.Codex.Hooks;

internal sealed record CodexHookDefinition(string Command, string PermissionCommand, int TimeoutSeconds)
{
    internal const string PermissionEvent = "PermissionRequest";

    internal string CommandFor(string eventName) => eventName == PermissionEvent ? PermissionCommand : Command;

    internal JsonObject CreateHandler(string eventName) => new()
    {
        ["type"] = "command",
        ["command"] = CommandFor(eventName),
        ["timeout"] = TimeoutSeconds
    };
}
