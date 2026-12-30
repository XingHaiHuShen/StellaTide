using System.Text.Json;
using System.Text.Json.Nodes;
using StellaTide.Infrastructure.Codex.Hooks;

namespace StellaTide.Core.Tests;

public sealed class CodexHookRulesTests
{
    private const string Path = "/synthetic/home/hooks.json";
    private static readonly CodexHookDefinition Definition = new("lifecycle", "approval", 3);

    [Theory]
    [InlineData("[features]\nhooks = false", true)]
    [InlineData("[ features ] # comment\n\"hooks\" = false # disabled", true)]
    [InlineData("['features']\n'hooks'=false", true)]
    [InlineData("features.hooks = false", true)]
    [InlineData("features = { hooks = false }", true)]
    [InlineData("features = { x = true, 'hooks' = false, y = true } # comment", true)]
    [InlineData("features = {\n  # hooks = true\n  codex_hooks = false,\n}", true)]
    [InlineData("[features]\ncodex_hooks = false", true)]
    [InlineData("'features'.\"codex_hooks\" = false", true)]
    [InlineData("features = { hooks = true, codex_hooks = false }", false)]
    [InlineData("[features]\ncodex_hooks = true\nhooks = false", true)]
    [InlineData("[project]\nfeatures = { hooks = false }", false)]
    [InlineData("features = { other = true } # hooks = false", false)]
    [InlineData("features = { other = 'literal, hooks = false', hooks = true }", false)]
    [InlineData("features = { other = { value = true, hooks = false } }", false)]
    [InlineData("features = { other = \"# quoted\", hooks = false }", true)]
    [InlineData("note = \"features = { hooks = false }\"", false)]
    [InlineData("note = \"\"\"\n[features]\nhooks = false\n\"\"\"", false)]
    [InlineData("note = '''\nfeatures = { hooks = false }\n'''", false)]
    [InlineData("note = '''\n[other]\n'''\nfeatures.hooks = false", true)]
    [InlineData("features = { hooks = \"false\" }", false)]
    [InlineData("[features]\ncodex_hooks = 'false'", false)]
    [InlineData("[features]\nhooks = true\n[other]\nhooks=false", false)]
    [InlineData("[features]\n# hooks = false", false)]
    [InlineData("[features]\n[[other]]\nhooks=false", false)]
    public void DetectsExplicitFeatureOptOut(string config, bool disabled) =>
        Assert.Equal(disabled, CodexHookConfiguration.Disabled(config.Split('\n')));

    [Fact]
    public void EditKeepsCustomHandlersInPlaceAndReportsOnlyChangesToManagedCommands()
    {
        static CodexHookEdit Edit(JsonObject document, bool install) => CodexHookConfiguration.Edit(
            document, Definition, install, (_, group) => group.Count == 1, (_, command) => command == "former");
        var root = JsonNode.Parse("""
            {"hooks":{"Stop":[
              {"hooks":[
                {"type":"command","command":"other","timeout":3},
                {"type":"command","command":"lifecycle","timeout":3},
                {"type":"command","command":"former","timeout":3}
              ]},
              {"matcher":"specific","hooks":[{"type":"command","command":"lifecycle","timeout":3}]}
            ]}}
            """)!.AsObject();
        var changes = Edit(root, true);
        Assert.True(changes.HasRecognizedHandlers);
        Assert.False(changes.PermissionOnlyUpdate);
        Assert.Equal(4, changes.Changes.Count(change => change.Added));
        Assert.Equal("former", Assert.Single(changes.Changes, change => !change.Added).Command);
        Assert.Equal("other", root["hooks"]!["Stop"]![0]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Equal("lifecycle", root["hooks"]!["Stop"]![0]!["hooks"]![1]!["command"]!.GetValue<string>());
        Assert.False(Edit(root, true).HasChanges);
        root["hooks"]!.AsObject().Remove("PermissionRequest");
        Assert.True(Edit(root, true).PermissionOnlyUpdate);
        Assert.Equal(5, Edit(root, false).Changes.Count);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"hooks":{"Stop":[
              {"hooks":[{"type":"command","command":"other","timeout":3}]},
              {"matcher":"specific","hooks":[{"type":"command","command":"lifecycle","timeout":3}]}
            ]}}
            """), root));
    }

    [Theory]
    [InlineData("source", "project")]
    [InlineData("sourcePath", "/somewhere/else/hooks.json")]
    [InlineData("handlerType", "prompt")]
    [InlineData("handlerType", null)]
    [InlineData("matcher", "Bash")]
    [InlineData("command", "lifecycle")]
    [InlineData("async", true)]
    [InlineData("timeoutSec", 9)]
    [InlineData("timeoutSec", null)]
    [InlineData("enabled", false)]
    [InlineData("enabled", null)]
    [InlineData("eventName", "stop")]
    [InlineData("trustStatus", "unknown")]
    [InlineData("trustStatus", "managed")]
    public void PathScopedTrustRequiresTheConfiguredEnabledUserCommand(string property, object? value)
    {
        var trust = new CodexHookTrust(Definition, Path);
        var hook = Permission();
        Assert.Equal(CodexHookTrustEvaluation.Active, trust.ParsePermission(Reply(hook)));
        if (value is null) hook.Remove(property);
        else hook[property] = JsonSerializer.SerializeToNode(value);
        Assert.Equal(property == "enabled" && value is false
            ? CodexHookTrustEvaluation.Disabled : CodexHookTrustEvaluation.Unavailable,
            trust.ParsePermission(Reply(hook)));
    }

    [Fact]
    public void AmbiguousOrBrokenConfigurationCannotSupplyTrust()
    {
        var trust = new CodexHookTrust(Definition, Path);
        var untrusted = Permission();
        untrusted["trustStatus"] = "untrusted";
        Assert.Equal(CodexHookTrustEvaluation.Unavailable, trust.ParsePermission(Reply(Permission(), untrusted)));
        var project = Permission();
        project["source"] = "project";
        Assert.Equal(CodexHookTrustEvaluation.ApprovalRequired, trust.ParsePermission(Reply(project, untrusted)));
        var invalid = JsonSerializer.SerializeToElement(new
        {
            data = new[] { new { hooks = new[] { Permission() }, errors = new[] { new { message = "synthetic" } } } }
        });
        Assert.Equal(CodexHookTrustEvaluation.Unavailable, trust.ParsePermission(invalid));
    }

    private static JsonObject Permission() => new()
    {
        ["source"] = "user", ["sourcePath"] = Path, ["handlerType"] = "command", ["command"] = "approval",
        ["timeoutSec"] = 3, ["eventName"] = "permissionRequest", ["enabled"] = true, ["trustStatus"] = "trusted"
    };

    private static JsonElement Reply(params JsonObject[] hooks) =>
        JsonSerializer.SerializeToElement(new { data = new[] { new { hooks } } });
}
