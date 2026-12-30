using System.Text.Json;
using System.Text.Json.Nodes;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;
using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac.Tests;

public sealed class MacActivityHooksTests : IDisposable
{
    private const string Executable = "/Applications/Team's $HOME 目录/StellaTide.app/Contents/MacOS/StellaTide";
    private const string Quoted = "'/Applications/Team'\\''s $HOME 目录/StellaTide.app/Contents/MacOS/StellaTide'";
    private const string Moved = "/Applications/StellaTide.app/Contents/MacOS/StellaTide";
    private static readonly string[] Events = ["userPromptSubmit", "stop", "interrupt", "sessionEnd", "permissionRequest"];
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("stellatide-mac-hooks-");
    private readonly Session _session = new();
    private string Home => MacBundleVerifierCheck.PhysicalPath(_temp.FullName);
    private string Hooks => Path.Combine(Home, "hooks.json");
    private string Config => Path.Combine(Home, "config.toml");
    private MacActivityHooks Service(string path = Executable) => new(Home, path, _session);
    private JsonObject Document() => JsonNode.Parse(File.ReadAllText(Hooks))!.AsObject();
    private static void Install(MacActivityHooks service) =>
        service.ApplyChange(service.PrepareChange(ActivityHookChangeKind.Install));

    [Fact]
    public async Task PreviewAndStatusAreReadOnlyAndInstallWritesOnlyFiveQuotedHandlers()
    {
        var service = Service();
        Assert.Equal(ActivityHookSetupState.NotInstalled, (await service.GetStatusAsync()).State);
        var preview = service.PrepareChange(ActivityHookChangeKind.Install);
        Assert.Empty(_temp.EnumerateFileSystemInfos());
        Assert.Equal(0, _session.Requests);
        Assert.Contains(Quoted + " --activity-hook", preview.ProposedContent, StringComparison.Ordinal);
        Assert.Contains(Quoted + " --activity-permission", preview.ProposedContent, StringComparison.Ordinal);
        service.ApplyChange(preview);
        Assert.Single(_temp.EnumerateFiles());
        var events = Document()["hooks"]!.AsObject();
        Assert.Equal(["UserPromptSubmit", "Stop", "SessionEnd", "Interrupt", "PermissionRequest"],
            events.Select(pair => pair.Key));
        foreach (var (name, item) in events)
        {
            var group = Assert.Single(item!.AsArray())!;
            var handler = Assert.Single(group["hooks"]!.AsArray())!;
            Assert.Equal(3, handler.AsObject().Count);
            Assert.Equal("command", handler["type"]!.GetValue<string>());
            Assert.Equal(3, handler["timeout"]!.GetValue<int>());
            Assert.Equal(Quoted + (name == "PermissionRequest" ? " --activity-permission" : " --activity-hook"),
                handler["command"]!.GetValue<string>());
        }
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Hooks));
        Assert.False(service.PrepareChange(ActivityHookChangeKind.Install).HasChanges);
        Assert.False(File.Exists(Config));
    }

    [Fact]
    public async Task MovedAppRequiresReviewAndPreservesCustomAndThirdPartyHooksDuringReplacementAndRemoval()
    {
        JsonObject Handler(string command, int timeout = 3) => new()
        {
            ["command"] = command, ["type"] = "command", ["timeout"] = timeout
        };
        var old = Quoted + " --activity-hook";
        var original = new JsonObject
        {
            ["unknown"] = "private",
            ["hooks"] = new JsonObject
            {
                ["SessionEnd"] = new JsonArray(
                    new JsonObject { ["matcher"] = "custom", ["hooks"] = new JsonArray(Handler(old)) },
                    new JsonObject
                    {
                        ["hooks"] = new JsonArray(Handler(old, 9), Handler(old + " --private"),
                            Handler("private"), Handler("'/bad' && '/Applications/StellaTide.app/Contents/MacOS/StellaTide' --activity-hook"))
                    })
            }
        };
        File.WriteAllText(Hooks, original.ToJsonString());
        File.WriteAllText(Config, "# private\n");
        Install(Service());
        var moved = Service(Moved);
        var status = await moved.GetStatusAsync();
        Assert.Equal(ActivityHookSetupState.UpdateRequired, status.State);
        Assert.True(status.HasInstalledHandlers);
        Assert.False(status.LifecycleHooksActive);
        Assert.Equal(0, _session.Requests);
        var update = moved.PrepareChange(ActivityHookChangeKind.Install);
        Assert.Contains(old, update.ProposedContent, StringComparison.Ordinal);
        Assert.Contains("'" + Moved + "' --activity-hook", update.ProposedContent, StringComparison.Ordinal);
        Assert.DoesNotContain("private", update.ProposedContent, StringComparison.Ordinal);
        Assert.DoesNotContain("&&", update.ProposedContent, StringComparison.Ordinal);
        moved.ApplyChange(update);
        Assert.False(moved.PrepareChange(ActivityHookChangeKind.Install).HasChanges);
        Assert.Equal(3, Document()["hooks"]!["SessionEnd"]!.AsArray().Count);
        var uninstall = moved.PrepareChange(ActivityHookChangeKind.Uninstall);
        Assert.DoesNotContain(old, uninstall.ProposedContent, StringComparison.Ordinal);
        moved.ApplyChange(uninstall);
        Assert.True(JsonNode.DeepEquals(original, Document()));
        Assert.Equal("# private\n", File.ReadAllText(Config));
    }

    [Theory]
    [InlineData("permissionRequest", "trusted", true, ActivityHookSetupState.Active)]
    [InlineData("permissionRequest", "managed", true, ActivityHookSetupState.InstalledStatusUnavailable)]
    [InlineData("permissionRequest", "untrusted", false, ActivityHookSetupState.ApprovalRequired)]
    [InlineData("permissionRequest", "modified", true, ActivityHookSetupState.Modified)]
    [InlineData("interrupt", "untrusted", true, ActivityHookSetupState.ApprovalRequired)]
    [InlineData("sessionEnd", "modified", false, ActivityHookSetupState.Modified)]
    [InlineData("stop", "trusted", false, ActivityHookSetupState.InstalledStatusUnavailable)]
    [InlineData("permissionRequest", "trusted", false, ActivityHookSetupState.InstalledStatusUnavailable)]
    [InlineData("userPromptSubmit", "unknown", true, ActivityHookSetupState.InstalledStatusUnavailable)]
    public async Task RecoveryRequiresAllFiveTrustedEnabledCommands(
        string eventName, string trust, bool enabled, ActivityHookSetupState expected)
    {
        var service = Service();
        Install(service);
        _session.Reply = () => Trust(eventName, trust, enabled);
        var status = await service.GetStatusAsync();
        Assert.Equal(expected, status.State);
        Assert.Equal(expected == ActivityHookSetupState.Active, status.LifecycleHooksActive);
        if (!enabled) Assert.False(status.PreserveRecoveryCursor);
        Assert.True(status.HasInstalledHandlers);
        Assert.Equal("hooks/list", _session.Method);
        Assert.Equal(Home, Assert.Single(_session.Parameters.GetProperty("cwds").EnumerateArray()).GetString());
    }

    [Fact]
    public void ReplacementRemovalAndReinstallNeverRenumberOtherHandlers()
    {
        Install(Service());
        var root = Document();
        var groups = root["hooks"]!["Stop"]!.AsArray();
        var original = groups[0]!.DeepClone();
        var other = JsonNode.Parse("""
            {"hooks":[{"type":"command","command":"first"},{"type":"command","command":"disabled"}]}
            """)!;
        groups.Add(other.DeepClone());
        groups.Add(original.DeepClone());
        groups.Add(other.DeepClone());
        groups.Add(original.DeepClone());
        groups.Add(original.DeepClone());
        File.WriteAllText(Hooks, root.ToJsonString());

        var moved = Service(Moved);
        Install(moved);
        groups = Document()["hooks"]!["Stop"]!.AsArray();
        Assert.Equal(4, groups.Count);
        Assert.Equal("'" + Moved + "' --activity-hook", groups[0]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(other, groups[1]));
        Assert.Empty(groups[2]!["hooks"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(other, groups[3]));
        moved.ApplyChange(moved.PrepareChange(ActivityHookChangeKind.Uninstall));
        groups = Document()["hooks"]!["Stop"]!.AsArray();
        Assert.Equal(4, groups.Count);
        Assert.Empty(groups[0]!["hooks"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(other, groups[1]));
        Assert.Empty(groups[2]!["hooks"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(other, groups[3]));
        Install(moved);
        groups = Document()["hooks"]!["Stop"]!.AsArray();
        Assert.Equal(5, groups.Count);
        Assert.True(JsonNode.DeepEquals(other, groups[1]));
        Assert.True(JsonNode.DeepEquals(other, groups[3]));
        Assert.Equal("'" + Moved + "' --activity-hook", groups[4]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.False(moved.PrepareChange(ActivityHookChangeKind.Install).HasChanges);
    }

    [Fact]
    public async Task CurrentCommandWinsOverAnOldDuplicateWithoutRelocatingIt()
    {
        var service = Service();
        Install(service);
        var root = Document();
        var groups = root["hooks"]!["Stop"]!.AsArray();
        var previous = groups[0]!.DeepClone();
        previous["hooks"]![0]!["command"] = "'" + Moved + "' --activity-hook";
        groups.Insert(0, previous);
        File.WriteAllText(Hooks, root.ToJsonString());
        Assert.Equal(ActivityHookSetupState.UpdateRequired, (await service.GetStatusAsync()).State);
        Install(service);
        groups = Document()["hooks"]!["Stop"]!.AsArray();
        Assert.Equal(2, groups.Count);
        Assert.Empty(groups[0]!["hooks"]!.AsArray());
        Assert.Equal(Quoted + " --activity-hook", groups[1]!["hooks"]![0]!["command"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("Stop", "matcher")]
    [InlineData("UserPromptSubmit", "async")]
    [InlineData("Interrupt", "statusMessage")]
    public async Task CustomCommandsIndistinguishableFromTheInstalledCommandNeedReview(string name, string field)
    {
        var service = Service();
        Install(service);
        var root = Document();
        var group = root["hooks"]![name]![0]!;
        if (field == "matcher") group[field] = "specific";
        else group["hooks"]![0]![field] = field == "async" ? JsonValue.Create(false) : "custom";
        File.WriteAllText(Hooks, root.ToJsonString());
        Assert.Equal("hookConflict", (await service.GetStatusAsync()).Detail);
        Assert.Throws<InvalidOperationException>(() => service.PrepareChange(ActivityHookChangeKind.Install));
        service.ApplyChange(service.PrepareChange(ActivityHookChangeKind.Uninstall));
        Assert.True(JsonNode.DeepEquals(group, Document()["hooks"]![name]![0]));
    }

    [Fact]
    public async Task MatchingCommandInsideAMixedGroupBlocksDuplicateInstallAndKeepsOtherSlotsIntact()
    {
        var service = Service();
        Install(service);
        var root = Document();
        var group = root["hooks"]!["PermissionRequest"]![0]!;
        group["hooks"]!.AsArray().Add(JsonNode.Parse("""{"type":"command","command":"other"}"""));
        File.WriteAllText(Hooks, root.ToJsonString());
        var status = await service.GetStatusAsync();
        Assert.Equal(ActivityHookSetupState.Error, status.State);
        Assert.Equal("hookConflict", status.Detail);
        Assert.True(status.HasInstalledHandlers);
        Assert.Throws<InvalidOperationException>(() => service.PrepareChange(ActivityHookChangeKind.Install));
        Assert.True(JsonNode.DeepEquals(root, Document()));
        service.ApplyChange(service.PrepareChange(ActivityHookChangeKind.Uninstall));
        var remaining = Document()["hooks"]!.AsObject();
        Assert.Single(remaining);
        Assert.True(JsonNode.DeepEquals(group, remaining["PermissionRequest"]![0]));
        Assert.False((await service.GetStatusAsync()).HasInstalledHandlers);
        Assert.Equal(0, _session.Requests);
    }

    [Fact]
    public async Task PartialInstallationNeverStartsTheCliOrLocalRecovery()
    {
        var service = Service();
        Install(service);
        var document = Document();
        document["hooks"]!.AsObject().Remove("PermissionRequest");
        File.WriteAllText(Hooks, document.ToJsonString());
        var status = await service.GetStatusAsync();
        Assert.Equal(ActivityHookSetupState.UpdateRequired, status.State);
        Assert.False(status.LifecycleHooksActive);
        Assert.Equal(0, _session.Requests);
        var preview = service.PrepareChange(ActivityHookChangeKind.Install);
        Assert.DoesNotContain(" --activity-hook", preview.ProposedContent, StringComparison.Ordinal);
        Assert.Contains(" --activity-permission", preview.ProposedContent, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[features]\nhooks = false\n")]
    [InlineData("[features]\ncodex_hooks = false\n")]
    [InlineData("features = { hooks = false }\n")]
    [InlineData("features = {\n  codex_hooks = false,\n}\n")]
    public async Task DisablementKeepsRemovalAvailableAndNeverChangesCodexOptions(string disabled)
    {
        var service = Service();
        Install(service);
        File.WriteAllText(Config, disabled);
        var status = await service.GetStatusAsync();
        Assert.Equal(ActivityHookSetupState.HooksDisabled, status.State);
        Assert.True(status.HasInstalledHandlers);
        Assert.Throws<InvalidOperationException>(() => service.PrepareChange(ActivityHookChangeKind.Install));
        service.ApplyChange(service.PrepareChange(ActivityHookChangeKind.Uninstall));
        Assert.False((await service.GetStatusAsync()).HasInstalledHandlers);
        Assert.Equal(disabled, File.ReadAllText(Config));
        Assert.Equal(0, _session.Requests);
    }

    [Fact]
    public async Task StaleResponseAndTransportFailureNeverEnableRecoveryOrDiscloseRawErrors()
    {
        var service = Service();
        Install(service);
        _session.Reply = () =>
        {
            File.AppendAllText(Hooks, "\n");
            return Trust();
        };
        Assert.False((await service.GetStatusAsync()).LifecycleHooksActive);
        _session.Reply = () => throw new IOException("private");
        var status = await service.GetStatusAsync();
        Assert.Equal(ActivityHookSetupState.InstalledStatusUnavailable, status.State);
        Assert.Null(status.Detail);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetStatusAsync(new CancellationToken(true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnyExternalEditInvalidatesTheReviewedCommands(bool changeConfig)
    {
        var service = Service();
        Install(service);
        var preview = service.PrepareChange(ActivityHookChangeKind.Uninstall);
        File.AppendAllText(changeConfig ? Config : Hooks, "\n");
        var before = File.ReadAllBytes(Hooks);
        Assert.Throws<InvalidOperationException>(() => service.ApplyChange(preview));
        Assert.Equal(before, File.ReadAllBytes(Hooks));
        Assert.Empty(_temp.EnumerateFiles("*.tmp"));
    }

    [Fact]
    public void OnlyTheReviewedInstanceCanBeAppliedOnce()
    {
        var service = Service();
        var preview = service.PrepareChange(ActivityHookChangeKind.Install);
        Assert.Throws<InvalidOperationException>(() => Service().ApplyChange(preview));
        Assert.Throws<InvalidOperationException>(() => service.ApplyChange(preview with { ProposedContent = "" }));
        Assert.False(File.Exists(Hooks));
        var accepted = service.PrepareChange(ActivityHookChangeKind.Install);
        service.ApplyChange(accepted);
        Assert.Throws<InvalidOperationException>(() => service.ApplyChange(accepted));
    }

    [Theory]
    [InlineData("")]
    [InlineData("StellaTide.app/Contents/MacOS/StellaTide")]
    [InlineData("/Applications/StellaTide.app/Contents/MacOS/Other")]
    [InlineData("/private/var/folders/x/AppTranslocation/y/d/StellaTide.app/Contents/MacOS/StellaTide")]
    [InlineData("/Applications/../StellaTide.app/Contents/MacOS/StellaTide")]
    [InlineData("/Applications/\n/StellaTide.app/Contents/MacOS/StellaTide")]
    [InlineData("/Applications/\u2028/StellaTide.app/Contents/MacOS/StellaTide")]
    public async Task UnsafeLocationsNeverInstall(string executable)
    {
        var service = Service(executable);
        var status = await service.GetStatusAsync();
        Assert.Equal(ActivityHookSetupState.Error, status.State);
        Assert.Equal("unsafeLocation", status.Detail);
        Assert.Throws<InvalidOperationException>(() => service.PrepareChange(ActivityHookChangeKind.Install));
        Assert.False(File.Exists(Hooks));
        Assert.Equal(0, _session.Requests);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"hooks":null}""")]
    [InlineData("""{"hooks":{"Stop":null}}""")]
    [InlineData("""{"hooks":{"Stop":[{}]}}""")]
    [InlineData("""{"hooks":{"Stop":[{"hooks":[42]}]}}""")]
    [InlineData("""{"hooks":{"Stop":[{"hooks":[{"type":"command"}]}]}}""")]
    [InlineData("""{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"other","timeout":"bad"}]}]}}""")]
    [InlineData("""{"hooks":{"Stop":[{"matcher":42,"hooks":[]}]}}""")]
    [InlineData("""{"hooks":{},"hooks":{}}""")]
    public async Task MalformedFilesAreLeftAlone(string content)
    {
        var service = Service();
        File.WriteAllText(Hooks, content);
        Assert.Equal(ActivityHookSetupState.Error, (await service.GetStatusAsync()).State);
        Assert.ThrowsAny<JsonException>(() => service.PrepareChange(ActivityHookChangeKind.Install));
        Assert.Equal(content, File.ReadAllText(Hooks));
        Assert.Equal(0, _session.Requests);
    }

    [Fact]
    public async Task LinksAreRejectedEvenAfterPreview()
    {
        var service = Service();
        var preview = service.PrepareChange(ActivityHookChangeKind.Install);
        string other = Path.Combine(Home, "other.json");
        File.WriteAllText(other, "{}");
        try { File.CreateSymbolicLink(Hooks, other); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return; }
        Assert.Throws<InvalidDataException>(() => service.ApplyChange(preview));
        Assert.Equal(ActivityHookSetupState.Error, (await service.GetStatusAsync()).State);
        Assert.Equal("{}", File.ReadAllText(other));
        Assert.NotNull(new FileInfo(Hooks).LinkTarget);
    }

    [Fact]
    public async Task LinkedHomeAndDanglingConfigCannotRedirectWrites()
    {
        string target = Directory.CreateDirectory(Path.Combine(Home, "owned")).FullName;
        string link = Path.Combine(Home, "link");
        try { Directory.CreateSymbolicLink(link, target); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return; }
        var linked = new MacActivityHooks(link, Executable, _session);
        Assert.Equal(ActivityHookSetupState.Error, (await linked.GetStatusAsync()).State);
        Assert.Throws<IOException>(() => linked.PrepareChange(ActivityHookChangeKind.Install));
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        File.CreateSymbolicLink(Config, Path.Combine(target, "missing.toml"));
        Assert.Equal(ActivityHookSetupState.Error, (await Service().GetStatusAsync()).State);
        Assert.False(File.Exists(Hooks));
    }

    [Fact]
    public async Task OversizeAndInvalidUtf8AreLeftUntouched()
    {
        var service = Service();
        var oversized = new byte[1024 * 1024 + 1];
        File.WriteAllBytes(Hooks, oversized);
        Assert.Equal(ActivityHookSetupState.Error, (await service.GetStatusAsync()).State);
        Assert.Throws<InvalidDataException>(() => service.PrepareChange(ActivityHookChangeKind.Install));
        Assert.Equal(oversized, File.ReadAllBytes(Hooks));
        byte[] invalid = [0x7b, 0x22, 0xff, 0x22, 0x3a, 0x31, 0x7d];
        File.WriteAllBytes(Hooks, invalid);
        Assert.Equal(ActivityHookSetupState.Error, (await service.GetStatusAsync()).State);
        Assert.Throws<System.Text.DecoderFallbackException>(() => service.PrepareChange(ActivityHookChangeKind.Install));
        Assert.Equal(invalid, File.ReadAllBytes(Hooks));
    }

    private JsonElement Trust(string changed = "", string trust = "trusted", bool enabled = true)
    {
        var hooks = Events.Select(name => new
            {
                eventName = name, source = "user", sourcePath = Hooks, handlerType = "command",
                command = Quoted + (name == "permissionRequest" ? " --activity-permission" : " --activity-hook"),
                timeoutSec = 3, enabled = name != changed || enabled,
                trustStatus = name == changed ? trust : "trusted"
            });
        return JsonSerializer.SerializeToElement(new { data = new[] { new { cwd = Home, hooks } } });
    }

    private sealed class Session : ICodexAppServerSession
    {
        public event EventHandler<string>? NotificationReceived { add { } remove { } }
        public event EventHandler<string>? DiagnosticMessage { add { } remove { } }
        internal string? Method { get; private set; }
        internal JsonElement Parameters { get; private set; }
        internal int Requests { get; private set; }
        internal Func<JsonElement> Reply { get; set; } = () => throw new InvalidOperationException();

        public Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken cancellationToken)
        {
            Requests++;
            Method = method;
            Parameters = JsonSerializer.SerializeToElement(parameters);
            return Task.FromResult(Reply());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
