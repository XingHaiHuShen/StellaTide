using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Codex.Hooks;

internal readonly record struct HookChange(string EventName, string Command, bool Added);

internal sealed record CodexHookEdit(bool HasRecognizedHandlers, IReadOnlyList<HookChange> Changes)
{
    internal bool HasChanges => Changes.Count > 0;
    internal bool PermissionOnlyUpdate => HasChanges &&
        Changes.All(change => change.EventName == CodexHookDefinition.PermissionEvent);
}

internal static class CodexHookConfiguration
{
    private static readonly string[] Events =
        ["UserPromptSubmit", "Stop", "SessionEnd", "Interrupt", CodexHookDefinition.PermissionEvent];

    // Only edit the supplied in-memory document. Each host owns its file and preview.
    internal static CodexHookEdit Edit(JsonObject root, CodexHookDefinition definition, bool install,
        Func<string, JsonObject, bool> managedGroup, Func<string, string, bool>? previousCommand = null)
    {
        if (root["hooks"] is not null and not JsonObject)
            throw new JsonException("'hooks' is not a JSON object.");
        var hooks = root["hooks"] as JsonObject;
        if (hooks is null)
        {
            if (!install) return new(false, []);
            root["hooks"] = hooks = new JsonObject();
        }

        var found = false;
        var changes = new List<HookChange>();
        foreach (var name in Events)
        {
            if (hooks[name] is not null and not JsonArray)
                throw new JsonException($"hooks.{name} is not a JSON array.");
            var groups = hooks[name] as JsonArray;
            if (groups is null)
            {
                if (!install) continue;
                hooks[name] = groups = new JsonArray();
            }

            var expected = definition.CreateHandler(name);
            var matches = new List<(JsonObject Group, JsonNode Handler, string Command)>();
            int? beforeOther = null, current = null;
            foreach (var group in groups.OfType<JsonObject>())
            {
                if (!managedGroup(name, group) || group["hooks"] is not JsonArray handlers) continue;
                var first = matches.Count;
                foreach (var node in handlers)
                {
                    // An old installation may differ only in its exact, host-recognized command.
                    if (node is JsonObject handler && handler["command"] is JsonValue value &&
                        value.TryGetValue<string>(out var command) &&
                        (JsonNode.DeepEquals(handler, expected) ||
                            previousCommand is not null && handler.Count == expected.Count &&
                            JsonNode.DeepEquals(handler["type"], expected["type"]) &&
                            JsonNode.DeepEquals(handler["timeout"], expected["timeout"]) &&
                            previousCommand(name, command)))
                    {
                        if (matches.Count == first && command == definition.CommandFor(name)) current ??= first;
                        matches.Add((group, handler, command));
                    }
                    else if (matches.Count > first)
                    {
                        // Upgrading this slot can keep a later third-party command in place,
                        // even if the current command also exists in a removable position.
                        beforeOther = first;
                    }
                }
            }

            found |= matches.Count > 0;
            if (install && matches.Count == 1 && matches[0].Command == definition.CommandFor(name)) continue;
            // Codex keys trust and enablement by event, group index and handler index.
            // Only a group's first matched slot can survive consolidation without moving.
            if (install && matches.Count == 0)
            {
                groups.Add(new JsonObject { ["hooks"] = new JsonArray(expected) });
                changes.Add(new(name, definition.CommandFor(name), Added: true));
                continue;
            }
            if (install)
            {
                var command = definition.CommandFor(name);
                var index = beforeOther ?? current ?? 0;
                var retained = matches[index];
                matches.RemoveAt(index);
                if (retained.Command != command)
                {
                    retained.Handler["command"] = command;
                    changes.Add(new(name, retained.Command, Added: false));
                    changes.Add(new(name, command, Added: true));
                }
            }
            matches.Reverse();
            foreach (var (group, handler, command) in matches)
            {
                var handlers = group["hooks"]!.AsArray();
                // Working backwards, any later handler still present must keep
                // its slot. There is no empty placeholder for a single handler.
                if (handlers[^1] != handler)
                {
                    // PermissionRequest is checked last. A conflict confined to
                    // that event leaves all four lifecycle commands intact.
                    throw new HookPositionConflictException
                    {
                        PermissionOnlyUpdate = install && name == CodexHookDefinition.PermissionEvent &&
                            changes.All(change => change.EventName == CodexHookDefinition.PermissionEvent)
                    };
                }
                handlers.RemoveAt(handlers.Count - 1);
                // An empty nonterminal group keeps later third-party keys unchanged.
                if (handlers.Count == 0 && group.Count == 1 && group == groups[^1])
                    groups.Remove(group);
                changes.Add(new(name, command, Added: false));
            }
            if (matches.Count > 0 && groups.Count == 0)
                hooks.Remove(name);
        }
        return new(found, changes);
    }

    internal static bool Disabled(IEnumerable<string> lines)
    {
        var section = "";
        var legacyDisabled = false;
        var explicitlyEnabled = false;
        foreach (var setting in Settings(lines))
        {
            if (setting.StartsWith('['))
            {
                section = setting == "[features]" ? "features." : "other.";
                continue;
            }
            switch (section + setting)
            {
                case "features.hooks=false": return true;
                case "features.hooks=true": explicitlyEnabled = true; break;
                case "features.codex_hooks=false": legacyDisabled = true; break;
            }
        }
        // The current key takes precedence over codex_hooks in either order.
        return legacyDisabled && !explicitlyEnabled;
    }

    // Read only feature switches. Mask strings and nested values so examples in
    // instructions and comments cannot masquerade as settings. An inline features
    // table yields the same dotted keys as features.hooks = false.
    private static IEnumerable<string> Settings(IEnumerable<string> lines)
    {
        var text = new StringBuilder();
        var inline = false;
        var nested = 0;
        char multiline = '\0';
        foreach (var line in lines)
        {
            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                if (multiline != '\0')
                {
                    if (multiline == '"' && c == '\\') i++;
                    else if (c == multiline && IsTriple(line, i))
                    {
                        i += 2;
                        multiline = '\0';
                    }
                    continue;
                }
                if (c == '#') break;
                if (char.IsWhiteSpace(c)) continue;
                if (c is '"' or '\'')
                {
                    if (IsTriple(line, i))
                    {
                        multiline = c;
                        i += 2;
                        text.Append('?');
                        continue;
                    }
                    var start = ++i;
                    for (; i < line.Length && line[i] != c; i++)
                        if (c == '"' && line[i] == '\\') i++;
                    var key = i < line.Length ? line[start..i] : "";
                    if (nested == 0) text.Append(key is "features" or "hooks" or "codex_hooks" ? key : "?");
                }
                else if (nested > 0)
                {
                    if (c is '[' or '{') nested++;
                    else if (c is ']' or '}') nested--;
                }
                else if (!inline && c == '{' && text.ToString() == "features=")
                {
                    inline = true;
                    text.Clear();
                }
                else if (c == '{' || c == '[' && text.Length > 0 && text[^1] == '=')
                {
                    nested++;
                    text.Append('?');
                }
                else if (inline && c is ',' or '}')
                {
                    if (text.Length > 0) yield return "features." + text;
                    text.Clear();
                    inline = c != '}';
                }
                else text.Append(c);
            }
            if (text.Length > 0) yield return inline ? "features." + text : text.ToString();
            text.Clear();
        }

        static bool IsTriple(string line, int i) =>
            i + 2 < line.Length && line[i] == line[i + 1] && line[i] == line[i + 2];
    }
}
