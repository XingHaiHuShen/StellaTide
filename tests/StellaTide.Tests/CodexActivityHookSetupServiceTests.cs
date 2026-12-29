using System.Text.Json;
using System.Text.Json.Nodes;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Codex.Hooks;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

public sealed class CodexActivityHookSetupServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "StellaTide.Tests",
        Guid.NewGuid().ToString("N"));

    private string HooksPath => Path.Combine(_directory, "hooks.json");

    private string ConfigPath => Path.Combine(_directory, "config.toml");

    [Fact]
    public async Task MissingConfigurationIsReportedWithoutStartingAppServer()
    {
        var session = new FakeAppServerSession();
        var service = CreateService(session);

        var status = await service.GetStatusAsync();

        Assert.Equal(ActivityHookSetupState.NotInstalled, status.State);
        Assert.Equal(0, session.RequestCount);
    }

    [Fact]
    public async Task OriginalWidgetHandlersDoNotOfferAnUpdateOrRemoval()
    {
        Directory.CreateDirectory(_directory);
        var legacyCommand =
            $"\"{Path.Combine(_directory, "CodexUsageWidget.exe")}\" --codex-activity-hook";
        File.WriteAllText(HooksPath, $$"""
            {
              "hooks": {
                "UserPromptSubmit": [{ "hooks": [{ "type": "command", "command": {{JsonSerializer.Serialize(legacyCommand)}}, "timeout": 1 }] }],
                "Stop": [{ "hooks": [{ "type": "command", "command": {{JsonSerializer.Serialize(legacyCommand)}}, "timeout": 1 }] }],
                "SessionEnd": [{ "hooks": [{ "type": "command", "command": {{JsonSerializer.Serialize(legacyCommand)}}, "timeout": 1 }] }]
              }
            }
            """);
        var session = new FakeAppServerSession();

        var status = await CreateService(session).GetStatusAsync();
        var viewModel = ActivityHookSetupViewModel.FromStatus(status);

        Assert.Equal(ActivityHookSetupState.NotInstalled, status.State);
        Assert.True(viewModel.CanInstall);
        Assert.False(viewModel.CanUninstall);
        Assert.Equal(0, session.RequestCount);
    }

    [Fact]
    public async Task PartialStellaTideInstallationOffersUpdateAndRemoval()
    {
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        var configuration = JsonNode.Parse(File.ReadAllText(HooksPath))!;
        configuration["hooks"]!.AsObject().Remove("Interrupt");
        File.WriteAllText(HooksPath, configuration.ToJsonString());
        var session = new FakeAppServerSession();

        var status = await CreateService(session).GetStatusAsync();
        var viewModel = ActivityHookSetupViewModel.FromStatus(status);

        Assert.Equal(ActivityHookSetupState.UpdateRequired, status.State);
        Assert.True(viewModel.CanInstall);
        Assert.True(viewModel.CanUninstall);
        Assert.Equal(0, session.RequestCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LifecycleUpgradeRequiresReviewAndTrustOfTheNewCommands(bool utf8)
    {
        var manager = CreateManager();
        var current = manager.PlanInstall();
        var previous = utf8 ? CodexActivityHookDefinition.BeforeAtomicState : CodexActivityHookDefinition.BeforeUtf8;
        var old = JsonNode.Parse(current.ProposedContent)!;
        foreach (var (name, groups) in old["hooks"]!.AsObject())
            groups![0]!["hooks"]![0] = previous.CreateHandler(name);
        Directory.CreateDirectory(_directory);
        File.WriteAllText(HooksPath, old.ToJsonString());
        var session = new FakeAppServerSession
        {
            Result = CreateHooksListResult(previous.Command, "trusted", "trusted", "trusted",
                permissionCommand: previous.PermissionCommand)
        };
        var service = CreateService(session);
        var status = await service.GetStatusAsync();
        Assert.Equal(ActivityHookSetupState.UpdateRequired, status.State);
        Assert.False(status.LifecycleHooksActive);
        Assert.Equal(0, session.RequestCount);
        var preview = service.PrepareChange(ActivityHookChangeKind.Install);
        Assert.Equal(current.ProposedContent, preview.ProposedContent);
        Assert.Equal(old.ToJsonString(), File.ReadAllText(HooksPath));
        service.ApplyChange(preview);
        Assert.False(manager.PlanInstall().HasChanges);

        // A stale hooks/list can still say that the previous scripts are trusted.
        Assert.False((await service.GetStatusAsync()).LifecycleHooksActive);
        session.Result = CreateHooksListResult(CodexActivityHookBridge.Command,
            "modified", "trusted", "trusted", permissionStatus: "modified");
        var modified = await service.GetStatusAsync();
        Assert.Equal(ActivityHookSetupState.Modified, modified.State);
        Assert.False(modified.LifecycleHooksActive);
        session.Result = CreateHooksListResult(CodexActivityHookBridge.Command,
            "trusted", "trusted", "trusted", permissionStatus: "untrusted");
        var permission = await service.GetStatusAsync();
        Assert.Equal(ActivityHookSetupState.ApprovalRequired, permission.State);
        Assert.True(permission.LifecycleHooksActive);
        session.Result = CreateHooksListResult(CodexActivityHookBridge.Command, "trusted", "trusted", "trusted");
        Assert.Equal(ActivityHookSetupState.Active, (await service.GetStatusAsync()).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrustedLifecycleHooksContinueToWorkUntilPermissionUpdateIsInstalled(bool hasPreviousPermission)
    {
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        var configuration = JsonNode.Parse(File.ReadAllText(HooksPath))!;
        if (hasPreviousPermission)
            configuration["hooks"]!["PermissionRequest"]![0]!["hooks"]![0] =
                CodexActivityHookDefinition.BeforeUtf8.CreateHandler("PermissionRequest");
        else
            configuration["hooks"]!.AsObject().Remove("PermissionRequest");
        File.WriteAllText(HooksPath, configuration.ToJsonString());
        var session = new FakeAppServerSession
        {
            Result = CreateHooksListResult(
                CodexActivityHookBridge.Command, "trusted", "trusted", "trusted",
                includePermission: false)
        };

        var status = await CreateService(session).GetStatusAsync();

        Assert.Equal(ActivityHookSetupState.UpdateRequired, status.State);
        Assert.True(status.LifecycleHooksActive);
        Assert.True(ActivityHookSetupViewModel.FromStatus(status).CanInstall);
        Assert.Equal(1, session.RequestCount);

        session.Result = CreateHooksListResult(
            CodexActivityHookBridge.Command, "trusted", "untrusted", "trusted",
            includePermission: false);
        Assert.False((await CreateService(session).GetStatusAsync()).LifecycleHooksActive);
    }

    [Theory]
    [InlineData("trusted", true, null, ActivityHookSetupState.Active)]
    [InlineData("managed", true, "*", ActivityHookSetupState.Active)]
    [InlineData("untrusted", true, null, ActivityHookSetupState.ApprovalRequired)]
    [InlineData("modified", true, null, ActivityHookSetupState.Modified)]
    [InlineData("trusted", false, null, ActivityHookSetupState.InstalledStatusUnavailable)]
    [InlineData("trusted", true, "Bash", ActivityHookSetupState.InstalledStatusUnavailable)]
    [InlineData(null, true, null, ActivityHookSetupState.InstalledStatusUnavailable)]
    public async Task PermissionTrustIsReportedIndependentlyOfLifecycleTrust(
        string? permissionStatus, bool enabled, string? matcher, ActivityHookSetupState expected)
    {
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        var session = new FakeAppServerSession
        {
            Result = CreateHooksListResult(
                CodexActivityHookBridge.Command, "trusted", "trusted", "trusted",
                includePermission: permissionStatus is not null,
                permissionStatus: permissionStatus ?? "trusted",
                permissionEnabled: enabled, permissionMatcher: matcher)
        };

        var status = await CreateService(session).GetStatusAsync();

        Assert.Equal(expected, status.State);
        Assert.True(status.LifecycleHooksActive);
    }

    [Fact]
    public async Task ExistingThirdPartyAndCustomizedPermissionHooksCannotSupplyOrMaskTrust()
    {
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        var session = new FakeAppServerSession();
        var service = CreateService(session);
        var original = CreateHooksListResult(
            CodexActivityHookBridge.Command, "trusted", "trusted", "trusted",
            permissionStatus: "untrusted");
        var result = JsonNode.Parse(original.GetRawText())!;
        var hooks = result["data"]![0]!["hooks"]!.AsArray();
        var permission = hooks[^1]!;
        var thirdParty = permission.DeepClone();
        thirdParty["command"] = "other-tool";
        thirdParty["trustStatus"] = "trusted";
        hooks.Insert(0, thirdParty);
        var custom = permission.DeepClone();
        custom["trustStatus"] = "trusted";
        custom["timeoutSec"] = 25;
        hooks.Insert(0, custom);
        var specific = permission.DeepClone();
        specific["matcher"] = "Bash";
        specific["trustStatus"] = "trusted";
        hooks.Insert(0, specific);

        session.Result = ParseElement(result.ToJsonString());
        var pending = await service.GetStatusAsync();
        Assert.Equal(ActivityHookSetupState.ApprovalRequired, pending.State);
        Assert.True(pending.LifecycleHooksActive);

        hooks.RemoveAt(hooks.Count - 1);
        session.Result = ParseElement(result.ToJsonString());
        var unavailable = await service.GetStatusAsync();
        Assert.Equal(ActivityHookSetupState.InstalledStatusUnavailable, unavailable.State);
        Assert.True(unavailable.LifecycleHooksActive);

        specific["trustStatus"] = "untrusted";
        thirdParty["trustStatus"] = "untrusted";
        custom["trustStatus"] = "untrusted";
        permission["trustStatus"] = "trusted";
        hooks.Add(permission);
        session.Result = ParseElement(result.ToJsonString());
        Assert.Equal(ActivityHookSetupState.Active, (await service.GetStatusAsync()).State);
    }

    [Fact]
    public async Task LifecycleCommandInPermissionSlotCannotSatisfyPermissionTrust()
    {
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        var session = new FakeAppServerSession
        {
            Result = CreateHooksListResult(
                CodexActivityHookBridge.Command, "trusted", "trusted", "trusted",
                permissionCommand: CodexActivityHookBridge.Command)
        };
        var status = await CreateService(session).GetStatusAsync();
        Assert.Equal(ActivityHookSetupState.InstalledStatusUnavailable, status.State);
        Assert.True(status.LifecycleHooksActive);
    }

    [Fact]
    public async Task OriginalWidgetTrustCannotSatisfyMissingStellaTideInterrupt()
    {
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        var originalCommand = CodexActivityHookBridge.Command.Replace(
            "StellaTide", "CodexUsageWidget", StringComparison.Ordinal);
        var session = new FakeAppServerSession
        {
            Result = CreateHooksListResult(
                CodexActivityHookBridge.Command, "trusted", "trusted", "trusted",
                interruptCommand: originalCommand)
        };

        var status = await CreateService(session).GetStatusAsync();

        Assert.Equal(ActivityHookSetupState.InstalledStatusUnavailable, status.State);
    }

    [Fact]
    public async Task UntrustedStellaTideInterruptRequiresApproval()
    {
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        var session = new FakeAppServerSession
        {
            Result = CreateHooksListResult(
                CodexActivityHookBridge.Command, "trusted", "trusted", "trusted",
                interruptStatus: "untrusted")
        };

        var status = await CreateService(session).GetStatusAsync();

        Assert.Equal(ActivityHookSetupState.ApprovalRequired, status.State);
    }

    [Theory]
    [InlineData("trusted", "trusted", "trusted", ActivityHookSetupState.Active)]
    [InlineData("managed", "trusted", "trusted", ActivityHookSetupState.Active)]
    [InlineData("trusted", "untrusted", "trusted", ActivityHookSetupState.ApprovalRequired)]
    [InlineData("trusted", "trusted", "modified", ActivityHookSetupState.Modified)]
    public async Task InstalledConfigurationUsesCodexTrustStatus(
        string promptStatus,
        string stopStatus,
        string sessionStatus,
        ActivityHookSetupState expectedState)
    {
        var session = new FakeAppServerSession();
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        session.Result = CreateHooksListResult(
            CodexActivityHookBridge.Command,
            promptStatus,
            stopStatus,
            sessionStatus);
        var service = CreateService(session);

        var status = await service.GetStatusAsync();

        Assert.Equal(expectedState, status.State);
        Assert.Equal(expectedState == ActivityHookSetupState.Active, status.LifecycleHooksActive);
        Assert.Equal("hooks/list", session.LastMethod);
    }

    [Fact]
    public async Task TrustedButDisabledRuntimeHooksAreNotReportedAsActive()
    {
        var session = new FakeAppServerSession();
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        session.Result = CreateHooksListResult(
            CodexActivityHookBridge.Command,
            "trusted",
            "trusted",
            "trusted",
            enabled: false);

        var status = await CreateService(session).GetStatusAsync();

        Assert.Equal(ActivityHookSetupState.InstalledStatusUnavailable, status.State);
    }

    [Fact]
    public async Task RestrictiveMatcherIsNotReportedAsActive()
    {
        var session = new FakeAppServerSession();
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        session.Result = CreateHooksListResult(
            CodexActivityHookBridge.Command,
            "trusted",
            "trusted",
            "trusted",
            sessionMatcher: "clear");

        var status = await CreateService(session).GetStatusAsync();

        Assert.Equal(ActivityHookSetupState.InstalledStatusUnavailable, status.State);
    }

    [Fact]
    public async Task RelevantConfigurationErrorIsNotReportedAsActive()
    {
        var session = new FakeAppServerSession();
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        session.Result = CreateHooksListResult(
            CodexActivityHookBridge.Command,
            "trusted",
            "trusted",
            "trusted",
            errorsJson: """
                [{
                  "path": "C:\\Users\\example\\.codex\\hooks.json",
                  "message": "failed to load hook configuration"
                }]
                """);

        var status = await CreateService(session).GetStatusAsync();

        Assert.Equal(ActivityHookSetupState.InstalledStatusUnavailable, status.State);
    }

    [Fact]
    public async Task BenignWarningDoesNotBlockActiveHooks()
    {
        var session = new FakeAppServerSession();
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        session.Result = CreateHooksListResult(
            CodexActivityHookBridge.Command,
            "trusted",
            "trusted",
            "trusted",
            warningsJson: "[\"unrelated plugin hook could not be loaded\"]");

        var status = await CreateService(session).GetStatusAsync();

        Assert.Equal(ActivityHookSetupState.Active, status.State);
    }

    [Fact]
    public async Task MissingRuntimeHookIsReportedAsInstalledWithUnknownStatus()
    {
        var session = new FakeAppServerSession
        {
            Result = ParseElement(
                """{ "data": [{ "cwd": "C:\\\\work", "hooks": [], "errors": [], "warnings": [] }] }""")
        };
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());

        var status = await CreateService(session).GetStatusAsync();

        Assert.Equal(ActivityHookSetupState.InstalledStatusUnavailable, status.State);
    }

    [Fact]
    public async Task DisabledHooksWithoutInstalledHandlersDoNotOfferUninstall()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(ConfigPath, "[features]\nhooks = false\n");
        var session = new FakeAppServerSession();

        var status = await CreateService(session).GetStatusAsync();
        var viewModel = ActivityHookSetupViewModel.FromStatus(status);

        Assert.Equal(ActivityHookSetupState.HooksDisabled, status.State);
        Assert.Contains("explicitly disabled", status.Detail, StringComparison.Ordinal);
        Assert.False(status.HasInstalledHandlers);
        Assert.False(viewModel.CanUninstall);
        Assert.Equal(0, session.RequestCount);
    }

    [Fact]
    public async Task DisabledHooksWithInstalledHandlersOfferUninstallWithoutStartingAppServer()
    {
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        File.WriteAllText(ConfigPath, "[features]\nhooks = false\n");
        var session = new FakeAppServerSession();

        var status = await CreateService(session).GetStatusAsync();
        var viewModel = ActivityHookSetupViewModel.FromStatus(status);

        Assert.Equal(ActivityHookSetupState.HooksDisabled, status.State);
        Assert.True(status.HasInstalledHandlers);
        Assert.True(viewModel.CanUninstall);
        Assert.Equal(0, session.RequestCount);
    }

    [Fact]
    public void InstallAppliesTheReviewedContent()
    {
        var service = CreateService(new FakeAppServerSession());
        var preview = service.PrepareChange(ActivityHookChangeKind.Install);

        service.ApplyChange(preview);

        Assert.Equal(preview.ProposedContent, File.ReadAllText(HooksPath));
    }

    [Fact]
    public void ChangedConfigurationMustBeReviewedAgain()
    {
        var service = CreateService(new FakeAppServerSession());
        var preview = service.PrepareChange(ActivityHookChangeKind.Install);
        Directory.CreateDirectory(_directory);
        File.WriteAllText(HooksPath, """{ "description": "changed" }""");

        var exception = Assert.Throws<InvalidOperationException>(() =>
            service.ApplyChange(preview));

        Assert.Contains("changed after the preview", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("UserPromptSubmit", File.ReadAllText(HooksPath), StringComparison.Ordinal);
    }

    private CodexActivityHookSetupService CreateService(FakeAppServerSession session) =>
        new(CreateManager(), session, _directory);

    private CodexHookConfigurationManager CreateManager() => new(HooksPath, ConfigPath);

    private static JsonElement CreateHooksListResult(
        string command,
        string promptStatus,
        string stopStatus,
        string sessionStatus,
        bool enabled = true,
        string? sessionMatcher = null,
        string warningsJson = "[]",
        string errorsJson = "[]",
        string interruptStatus = "trusted",
        string? interruptCommand = null,
        bool includePermission = true,
        string permissionStatus = "trusted",
        bool permissionEnabled = true,
        string? permissionMatcher = null,
        string? permissionCommand = null)
    {
        var serializedCommand = JsonSerializer.Serialize(command);
        var permission = includePermission
            ? "," + CreateHookJson("permissionRequest",
                JsonSerializer.Serialize(permissionCommand ?? CodexActivityHookBridge.PermissionCommand),
                permissionStatus, permissionEnabled, permissionMatcher)
            : string.Empty;
        return ParseElement($$"""
            {
              "data": [{
                "cwd": "C:\\work",
                "errors": {{errorsJson}},
                "warnings": {{warningsJson}},
                "hooks": [
                  {{CreateHookJson("userPromptSubmit", serializedCommand, promptStatus, enabled, null)}},
                  {{CreateHookJson("stop", serializedCommand, stopStatus, enabled, null)}},
                  {{CreateHookJson("interrupt", JsonSerializer.Serialize(interruptCommand ?? command), interruptStatus, enabled, null)}},
                  {{CreateHookJson("sessionEnd", serializedCommand, sessionStatus, enabled, sessionMatcher)}}
                  {{permission}}
                ]
              }]
            }
            """);
    }

    private static string CreateHookJson(
        string eventName,
        string serializedCommand,
        string trustStatus,
        bool enabled,
        string? matcher) => $$"""
        {
          "key": "C:\\Users\\example\\.codex\\hooks.json:{{eventName}}:0:0",
          "eventName": "{{eventName}}",
          "handlerType": "command",
          "matcher": {{JsonSerializer.Serialize(matcher)}},
          "command": {{serializedCommand}},
          "timeoutSec": {{CodexActivityHookBridge.HookTimeoutSeconds}},
          "statusMessage": null,
          "additionalContextLimit": null,
          "sourcePath": "C:\\Users\\example\\.codex\\hooks.json",
          "source": "user",
          "pluginId": null,
          "displayOrder": 0,
          "enabled": {{enabled.ToString().ToLowerInvariant()}},
          "isManaged": false,
          "currentHash": "sha256:fixture",
          "trustStatus": "{{trustStatus}}"
        }
        """;

    private static JsonElement ParseElement(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class FakeAppServerSession : ICodexAppServerSession
    {
        public event EventHandler<string>? NotificationReceived;

        public event EventHandler<string>? DiagnosticMessage;

        public JsonElement Result { get; set; } = ParseElement("""{ "data": [] }""");

        public int RequestCount { get; private set; }

        public string? LastMethod { get; private set; }

        public Task<JsonElement> RequestAsync(
            string method,
            object? parameters,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            LastMethod = method;
            return Task.FromResult(Result);
        }

        public ValueTask DisposeAsync()
        {
            GC.KeepAlive(NotificationReceived);
            GC.KeepAlive(DiagnosticMessage);
            return ValueTask.CompletedTask;
        }
    }
}
