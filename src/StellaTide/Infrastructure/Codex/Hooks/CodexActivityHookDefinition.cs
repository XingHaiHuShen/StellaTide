using System.Text.Json.Nodes;

namespace StellaTide.Infrastructure.Codex.Hooks;

internal static class CodexActivityHookDefinition
{
    internal static CodexHookDefinition Current { get; } = new(
        CodexActivityHookBridge.Command,
        CodexActivityHookBridge.PermissionCommand,
        CodexActivityHookBridge.HookTimeoutSeconds);

    // v1.3.1 used the same scripts apart from the reader. Match the entire
    // original command only for reviewed edits, never for runtime trust.
    internal static CodexHookDefinition BeforeUtf8 { get; } = new(
        WithConsoleReader(Current.Command), WithConsoleReader(Current.PermissionCommand), 3);

    private static string WithConsoleReader(string command) =>
        command.Replace(CodexActivityHookBridge.ReadInput, "$h=[Console]::In.ReadToEnd()|ConvertFrom-Json;",
            StringComparison.Ordinal);

    public static JsonObject CreateCurrentHandler(string eventName) => Current.CreateHandler(eventName);
}
