using System.Text.Json.Nodes;

namespace StellaTide.Infrastructure.Codex.Hooks;

internal static class CodexActivityHookDefinition
{
    internal static CodexHookDefinition Current { get; } = new(
        CodexActivityHookBridge.Command,
        CodexActivityHookBridge.PermissionCommand,
        CodexActivityHookBridge.HookTimeoutSeconds);

    // Match the entire original command only for reviewed edits, never for runtime trust.
    internal static CodexHookDefinition BeforeAtomicState { get; } = new(
        CodexActivityHookBridge.BeforeAtomicState, Current.PermissionCommand, 3);

    internal static CodexHookDefinition BeforeUtf8 { get; } = new(
        WithConsoleReader(BeforeAtomicState.Command), WithConsoleReader(BeforeAtomicState.PermissionCommand), 3);

    internal static bool IsPreviousCommand(string name, string command) =>
        command == BeforeAtomicState.CommandFor(name) || command == BeforeUtf8.CommandFor(name);

    private static string WithConsoleReader(string command) =>
        command.Replace(CodexActivityHookBridge.ReadInput, "$h=[Console]::In.ReadToEnd()|ConvertFrom-Json;",
            StringComparison.Ordinal);

    public static JsonObject CreateCurrentHandler(string eventName) => Current.CreateHandler(eventName);
}
