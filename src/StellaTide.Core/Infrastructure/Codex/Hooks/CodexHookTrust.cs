using System.Text.Json;

namespace StellaTide.Infrastructure.Codex.Hooks;

internal sealed class CodexHookTrust(CodexHookDefinition definition, string? hooksPath = null)
{
    private static readonly string[] LifecycleEvents = ["userPromptSubmit", "stop", "interrupt", "sessionEnd"];
    private static readonly string[] PermissionEvents = ["permissionRequest"];

    internal CodexHookTrustEvaluation ParseLifecycle(JsonElement result) =>
        Parse(result, definition.Command, LifecycleEvents);

    internal CodexHookTrustEvaluation ParsePermission(JsonElement result) =>
        Parse(result, definition.PermissionCommand, PermissionEvents);

    private CodexHookTrustEvaluation Parse(JsonElement result, string expectedCommand, string[] requiredEvents)
    {
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("data", out var entries) ||
            entries.ValueKind != JsonValueKind.Array)
        {
            return CodexHookTrustEvaluation.Unavailable;
        }

        var matchingEntries = entries
            .EnumerateArray()
            .Where(entry => ReadHooks(entry).Any(hook => IsExpectedCommand(hook, expectedCommand)))
            .ToArray();
        if (matchingEntries.Any(HasConfigurationErrors))
        {
            return CodexHookTrustEvaluation.Unavailable;
        }

        var matchingHooks = matchingEntries
            .SelectMany(ReadHooks)
            .Where(hook => IsExpectedCommand(hook, expectedCommand))
            .ToArray();

        var requiredHooks = new List<JsonElement>(requiredEvents.Length);
        var complete = true;
        foreach (var name in requiredEvents)
        {
            var matches = matchingHooks.Where(hook =>
                ReadString(hook, "eventName") == name && HasMatchAllMatcher(hook)).ToArray();
            // A path-scoped request must identify one user handler per event.
            if (hooksPath is not null && matches.Length != 1)
                return CodexHookTrustEvaluation.Unavailable;
            // Unscoped replies can repeat a command. Check every copy so their
            // order cannot hide an explicit opt-out or fill in a missing event.
            complete &= matches.Length > 0;
            requiredHooks.AddRange(matches);
        }

        var statuses = requiredHooks
            .Select(hook => ReadString(hook, "trustStatus"))
            .ToArray();
        if (statuses.Any(status => string.Equals(status, "modified", StringComparison.Ordinal)))
        {
            return CodexHookTrustEvaluation.Modified;
        }

        if (statuses.Any(status => string.Equals(status, "untrusted", StringComparison.Ordinal)))
        {
            return CodexHookTrustEvaluation.ApprovalRequired;
        }

        // Explicit withdrawal takes precedence over missing evidence elsewhere
        // in the reply. A missing or malformed enabled flag proves neither state.
        if (requiredHooks.Any(hook => Enabled(hook) == JsonValueKind.False))
        {
            return CodexHookTrustEvaluation.Disabled;
        }

        if (!complete || requiredHooks.Any(hook => Enabled(hook) != JsonValueKind.True))
        {
            return CodexHookTrustEvaluation.Unavailable;
        }

        // User-file trust is explicit. Managed trust belongs to other sources.
        return statuses.All(status => status == "trusted" || hooksPath is null && status == "managed")
            ? CodexHookTrustEvaluation.Active
            : CodexHookTrustEvaluation.Unavailable;
    }

    private static IEnumerable<JsonElement> ReadHooks(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("hooks", out var hooks) ||
            hooks.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return hooks.EnumerateArray().Where(hook => hook.ValueKind == JsonValueKind.Object);
    }

    // A customized handler may contain the same script but have its own trust decision.
    private bool IsExpectedCommand(JsonElement hook, string expectedCommand)
    {
        if (ReadString(hook, "command") != expectedCommand) return false;
        var type = ReadString(hook, "handlerType");
        var hasTimeout = hook.TryGetProperty("timeoutSec", out var timeout);
        if (hasTimeout && (timeout.ValueKind != JsonValueKind.Number ||
            !timeout.TryGetInt32(out var seconds) || seconds != definition.TimeoutSeconds)) return false;

        // The Windows diagnostic also accepts older results without handler metadata.
        if (hooksPath is null) return type is null or "command";
        return type == "command" && hasTimeout && ReadString(hook, "source") == "user" &&
            ReadString(hook, "sourcePath") == hooksPath &&
            (!hook.TryGetProperty("async", out var asynchronous) || asynchronous.ValueKind == JsonValueKind.False);
    }

    private static bool HasConfigurationErrors(JsonElement entry) =>
        entry.TryGetProperty("errors", out var errors) &&
        errors.ValueKind == JsonValueKind.Array &&
        errors.GetArrayLength() > 0;

    private static bool HasMatchAllMatcher(JsonElement hook)
    {
        if (!hook.TryGetProperty("matcher", out var matcher) ||
            matcher.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        return matcher.ValueKind == JsonValueKind.String &&
            matcher.GetString() is "" or "*";
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static JsonValueKind Enabled(JsonElement hook) =>
        hook.TryGetProperty("enabled", out var value) ? value.ValueKind : JsonValueKind.Undefined;
}

internal enum CodexHookTrustEvaluation
{
    Unavailable,
    ApprovalRequired,
    Active,
    Modified,
    Disabled
}
