using System.Text.Json.Nodes;
using System.Text.Json;
using System.Diagnostics;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex.Hooks;

namespace StellaTide.Tests;

public sealed class CodexHookConfigurationManagerTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "StellaTide.Tests",
        Guid.NewGuid().ToString("N"));

    private string HooksPath => Path.Combine(_directory, "hooks.json");

    private string ConfigPath => Path.Combine(_directory, "config.toml");

    [Fact]
    public async Task HookWhileWidgetClosedRecoversStartAndStopFromMinimalState()
    {
        var pipeName = "StellaTide.Tests." + Guid.NewGuid().ToString("N");
        var info = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false)
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", CodexActivityHookBridge.BuildCommand(pipeName, _directory) })
        {
            info.ArgumentList.Add(argument);
        }
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync("""
            {"hook_event_name":"UserPromptSubmit","session_id":"session","turn_id":"turn","prompt":"private content E:\\中\\资料"}
            """);
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains("\"continue\":true", await stdout, StringComparison.Ordinal);
        Assert.Contains("delivery failed", await stderr, StringComparison.Ordinal);
        var path = Path.Combine(_directory, "session.json");
        var saved = File.ReadAllText(path);
        Assert.DoesNotContain("private content", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("资料", saved, StringComparison.Ordinal);
        var signal = JsonSerializer.Deserialize<CodexActivitySignal>(saved)!;

        var source = new CodexActivityPipeSignalSource(pipeName, stateDirectory: _directory);
        await using var monitor = new CodexActivityMonitor(source);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signals = 0;
        source.SignalReceived += _ => signals++;
        monitor.ActivityChanged += active => { if (active) { start.TrySetResult(); } else { stop.TrySetResult(); } };
        await monitor.StartAsync();
        await start.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(monitor.IsActive);
        Assert.True(monitor.IsUncertain);
        var stopped = signal with { Kind = CodexActivitySignalKind.TurnStopped, TimestampTicks = signal.TimestampTicks + 1 };
        File.WriteAllText(path, JsonSerializer.Serialize(stopped));
        await stop.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(monitor.IsActive);
        Assert.False(monitor.IsUncertain);
        Assert.Equal(2, signals);
    }

    [Fact]
    public void InstallCreatesNewHooksFile()
    {
        var manager = CreateManager();

        var plan = manager.PlanInstall();
        manager.Apply(plan);

        var hooks = JsonNode.Parse(File.ReadAllText(HooksPath))!["hooks"]!.AsObject();
        Assert.Single(hooks["UserPromptSubmit"]!.AsArray());
        Assert.Single(hooks["Stop"]!.AsArray());
        Assert.Single(hooks["Interrupt"]!.AsArray());
        Assert.Single(hooks["SessionEnd"]!.AsArray());
        var permission = Assert.Single(hooks["PermissionRequest"]!.AsArray());
        var handler = Assert.Single(permission!["hooks"]!.AsArray());
        Assert.Equal(CodexActivityHookBridge.PermissionCommand, handler!["command"]!.GetValue<string>());
        var content = File.ReadAllText(HooksPath);
        Assert.Contains("NamedPipeClientStream", content, StringComparison.Ordinal);
        Assert.DoesNotContain("CodexUsageWidget", content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("StellaTide.exe", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InstallMergesExistingHooksAndUnknownFields()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(HooksPath, """
            {
              "description": "keep me",
              "unknown": { "value": 42 },
              "hooks": {
                "PreToolUse": [{ "hooks": [{ "type": "command", "command": "other" }] }]
              }
            }
            """);
        var manager = CreateManager();

        manager.Apply(manager.PlanInstall());

        var root = JsonNode.Parse(File.ReadAllText(HooksPath))!.AsObject();
        Assert.Equal("keep me", root["description"]!.GetValue<string>());
        Assert.Equal(42, root["unknown"]!["value"]!.GetValue<int>());
        Assert.Single(root["hooks"]!["PreToolUse"]!.AsArray());
    }

    [Fact]
    public void PermissionUpgradeAppendsOneHandlerWithoutDisturbingExistingHooks()
    {
        WriteActivityHandlers((CodexActivityHookBridge.Command, CodexActivityHookBridge.HookTimeoutSeconds));
        var original = JsonNode.Parse(File.ReadAllText(HooksPath))!;
        var permission = CodexActivityHookDefinition.CreateCurrentHandler("PermissionRequest");
        var custom = permission.DeepClone();
        custom["timeout"] = 9;
        original["hooks"]!["PermissionRequest"] = new JsonArray(
            new JsonObject { ["matcher"] = "Bash", ["hooks"] = new JsonArray(permission) },
            new JsonObject { ["hooks"] = new JsonArray(custom) },
            new JsonObject { ["hooks"] = new JsonArray(CodexActivityHookDefinition.CreateCurrentHandler("Stop")) });
        File.WriteAllText(HooksPath, original.ToJsonString());
        var manager = CreateManager();
        var plan = manager.PlanInstall();
        Assert.True(plan.PermissionOnlyUpdate);
        var proposed = JsonNode.Parse(plan.ProposedContent)!;
        var permissions = proposed["hooks"]!["PermissionRequest"]!.AsArray();
        Assert.Equal(4, permissions.Count);
        var appended = Assert.Single(permissions[^1]!["hooks"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(permission, appended));
        permissions.RemoveAt(3);
        Assert.True(JsonNode.DeepEquals(original, proposed));

        manager.Apply(plan);
        Assert.False(manager.PlanInstall().HasChanges);
        manager.Apply(manager.PlanUninstall());
        var remaining = JsonNode.Parse(File.ReadAllText(HooksPath))!["hooks"]!;
        Assert.True(JsonNode.DeepEquals(original["hooks"]!["PermissionRequest"], remaining["PermissionRequest"]));
    }

    [Fact]
    public void PreviousCommandsExactlyMatchReleasedWindowsHooks()
    {
        // Captured from the generated v1.3.1 and v2.1.0 commands. Future edits to the
        // shared script must not silently change which old hooks we recognize.
        static string Digest(string command) => Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(command)));
        var previous = CodexActivityHookDefinition.BeforeUtf8;
        Assert.Equal("C69A4AA967877ED1BA0F335C8EBD55BBEC36DB16F79270F52C96F4BBA76FB1AC", Digest(previous.Command));
        Assert.Equal("450BE79DF282AF97C09DBF4CA66D5577FB9302B55CF3E909EBBFEF3D2E89E318", Digest(previous.PermissionCommand));
        Assert.Equal(3, previous.TimeoutSeconds);
        var utf8 = CodexActivityHookDefinition.BeforeAtomicState;
        Assert.Equal("B9BC15D02A7F01867F1BFA942D9488364FC726E7DEBAAB0D89618B6B1DAC8229", Digest(utf8.Command));
        Assert.Equal("13D8CFFEB95A963A4B9A729D8633CA9220BFABA6EBCD044B110D0F6A266C461C", Digest(utf8.PermissionCommand));
        Assert.Equal(3, utf8.TimeoutSeconds);
        Assert.Equal(utf8.PermissionCommand, CodexActivityHookDefinition.Current.PermissionCommand);
    }

    [Theory]
    [InlineData("Stop", false)]
    [InlineData("PermissionRequest", false)]
    [InlineData("Stop", true)]
    public void OnlyExactPreviousHooksAreReplacedInPlaceOrRemoved(string name, bool utf8)
    {
        var previous = utf8 ? CodexActivityHookDefinition.BeforeAtomicState : CodexActivityHookDefinition.BeforeUtf8;
        var custom = previous.CreateHandler(name);
        custom["timeout"] = 9;
        var extended = previous.CreateHandler(name);
        extended["command"] = previous.CommandFor(name) + ";exit 0";
        var extraField = previous.CreateHandler(name);
        extraField["async"] = true;
        var groups = new JsonArray(
            new JsonObject { ["hooks"] = new JsonArray(previous.CreateHandler(name)) },
            new JsonObject { ["hooks"] = new JsonArray(custom, extended, extraField) },
            new JsonObject { ["matcher"] = "custom", ["hooks"] = new JsonArray(previous.CreateHandler(name)) },
            new JsonObject { ["hooks"] = new JsonArray(previous.CreateHandler(name == "Stop" ? "PermissionRequest" : "Stop")) });
        var root = new JsonObject { ["hooks"] = new JsonObject { [name] = groups } };
        Directory.CreateDirectory(_directory);
        var original = root.ToJsonString();
        File.WriteAllText(HooksPath, original);
        var manager = CreateManager();
        var upgrade = manager.PlanInstall();
        var removal = manager.PlanUninstall();
        Assert.True(upgrade.HasRecognizedHandlers);
        Assert.True(removal.HasChanges);
        Assert.Equal(original, File.ReadAllText(HooksPath));

        groups[0]!["hooks"]![0] = CodexActivityHookDefinition.CreateCurrentHandler(name);
        Assert.True(JsonNode.DeepEquals(groups, JsonNode.Parse(upgrade.ProposedContent)!["hooks"]![name]));
        groups[0]!["hooks"]!.AsArray().Clear();
        Assert.True(JsonNode.DeepEquals(root, JsonNode.Parse(removal.ProposedContent)));
        manager.Apply(upgrade);
        Assert.False(manager.PlanInstall().HasChanges);
        manager.Apply(manager.PlanUninstall());
        Assert.True(JsonNode.DeepEquals(root, JsonNode.Parse(File.ReadAllText(HooksPath))));
    }

    [Fact]
    public void RepeatedInstallIsIdempotent()
    {
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());

        var secondPlan = manager.PlanInstall();

        Assert.False(secondPlan.HasChanges);
        Assert.Null(secondPlan.Error);
    }

    [Fact]
    public void InstalledHandlerIsIndependentOfExecutableLocation()
    {
        var firstWidgetPath = WidgetPath();
        var secondWidgetPath = Path.Combine(
            _directory,
            "Another Temporary Extraction",
            "StellaTide.exe");
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());

        var content = File.ReadAllText(HooksPath);
        var secondPlan = manager.PlanInstall();

        Assert.DoesNotContain(firstWidgetPath, content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secondWidgetPath, content, StringComparison.OrdinalIgnoreCase);
        Assert.False(secondPlan.HasChanges);
    }

    [Fact]
    public void UninstallRemovesOnlyExactWidgetHandlers()
    {
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        var root = JsonNode.Parse(File.ReadAllText(HooksPath))!.AsObject();
        root["hooks"]!["Stop"]!.AsArray().Add(new JsonObject
        {
            ["hooks"] = new JsonArray(new JsonObject
            {
                ["type"] = "command",
                ["command"] = "other-widget --codex-activity-hook",
                ["timeout"] = 1
            })
        });
        File.WriteAllText(HooksPath, root.ToJsonString());

        manager.Apply(manager.PlanUninstall());

        var content = File.ReadAllText(HooksPath);
        Assert.DoesNotContain(
            CodexActivityHookBridge.Command,
            content,
            StringComparison.Ordinal);
        Assert.Contains("other-widget --codex-activity-hook", content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"hooks":{},"hooks":{}}""")]
    public void MalformedExistingJsonRemainsUntouched(string malformed)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(HooksPath, malformed);
        var manager = CreateManager();

        var plan = manager.PlanInstall();

        Assert.NotNull(plan.Error);
        Assert.False(plan.HasChanges);
        Assert.Equal(malformed, File.ReadAllText(HooksPath));
    }

    [Fact]
    public void InstallationAndRemovalPreserveOriginalWidgetCommandsAndTrustPositions()
    {
        var originalPath = Path.Combine(_directory, "Old Portable's Folder", "CodexUsageWidget.exe");
        var escapedPath = originalPath.Replace("'", "''", StringComparison.Ordinal);
        var originalBridge = CodexActivityHookBridge.Command.Replace(
            "StellaTide", "CodexUsageWidget", StringComparison.Ordinal);
        WriteActivityHandlers(
            (originalBridge, 3),
            ($"\"{originalPath}\" --codex-activity-hook", 1),
            ($"& '{escapedPath}' --codex-activity-hook", 3),
            ("powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command " +
                $"\"& '{escapedPath}' --codex-activity-hook\"", 3),
            ("another command", 7));
        var original = File.ReadAllText(HooksPath);
        var originalRoot = JsonNode.Parse(original)!;
        var manager = CreateManager();

        Assert.False(manager.PlanUninstall().HasChanges);
        var install = manager.PlanInstall();

        Assert.False(install.HasRecognizedHandlers);
        Assert.Equal(original, File.ReadAllText(HooksPath));
        var preview = JsonNode.Parse(install.ProposedContent)!;
        foreach (var (eventName, groups) in originalRoot["hooks"]!.AsObject())
        {
            var proposed = preview["hooks"]![eventName]!.AsArray();
            Assert.Equal(groups!.AsArray().Count + 1, proposed.Count);
            for (var index = 0; index < groups.AsArray().Count; index++)
            {
                Assert.True(JsonNode.DeepEquals(groups[index], proposed[index]));
            }

            var added = Assert.Single(proposed[^1]!["hooks"]!.AsArray());
            Assert.Equal(CodexActivityHookBridge.Command, added!["command"]!.GetValue<string>());
        }

        manager.Apply(install);
        Assert.False(manager.PlanInstall().HasChanges);
        manager.Apply(manager.PlanUninstall());

        Assert.True(JsonNode.DeepEquals(originalRoot, JsonNode.Parse(File.ReadAllText(HooksPath))));
    }

    [Fact]
    public void DuplicateStellaTideHandlersAreConsolidatedWithoutChangingCustomDefinitions()
    {
        var command = CodexActivityHookBridge.Command;
        var timeout = CodexActivityHookBridge.HookTimeoutSeconds;
        WriteActivityHandlers((command, timeout), (command, 19), (command, timeout));
        var manager = CreateManager();
        var plan = manager.PlanInstall();
        Assert.True(plan.HasRecognizedHandlers);
        Assert.True(plan.HasChanges);
        manager.Apply(plan);
        Assert.False(manager.PlanInstall().HasChanges);

        manager.Apply(manager.PlanUninstall());

        var hooks = JsonNode.Parse(File.ReadAllText(HooksPath))!["hooks"]!.AsObject();
        foreach (var (_, groups) in hooks)
        {
            // Keep the custom command at its original Codex trust index.
            Assert.Equal(2, groups!.AsArray().Count);
            Assert.Empty(groups[0]!["hooks"]!.AsArray());
            var custom = Assert.Single(groups[1]!["hooks"]!.AsArray());
            Assert.Equal(command, custom!["command"]!.GetValue<string>());
            Assert.Equal(19, custom["timeout"]!.GetValue<int>());
        }
    }

    [Fact]
    public void UninstallPreservesOtherApplicationsAndUnknownDefinitions()
    {
        const string otherCommand = "other-app --codex-activity-hook";
        var unknownCommand = CodexActivityHookBridge.Command + " --unknown";
        WriteActivityHandlers(
            (CodexActivityHookBridge.Command, CodexActivityHookBridge.HookTimeoutSeconds),
            (otherCommand, 3),
            (unknownCommand, 3));
        var root = JsonNode.Parse(File.ReadAllText(HooksPath))!.AsObject();
        root["description"] = "keep me";
        root["unknown"] = new JsonObject { ["value"] = 42 };
        root["hooks"]!["PreToolUse"] = new JsonArray(new JsonObject
        {
            ["matcher"] = "Bash",
            ["hooks"] = new JsonArray(new JsonObject
            {
                ["type"] = "command",
                ["command"] = "other-hook"
            })
        });
        File.WriteAllText(HooksPath, root.ToJsonString());
        var manager = CreateManager();

        manager.Apply(manager.PlanUninstall());

        var content = File.ReadAllText(HooksPath);
        var result = JsonNode.Parse(content)!.AsObject();
        var remainingCommands = result["hooks"]!["Stop"]!.AsArray()
            .Select(group => group!["hooks"]!.AsArray())
            .SelectMany(handlers => handlers)
            .Select(handler => handler!["command"]!.GetValue<string>())
            .ToArray();
        Assert.Contains(otherCommand, remainingCommands);
        Assert.Contains(unknownCommand, remainingCommands);
        Assert.Equal("keep me", result["description"]!.GetValue<string>());
        Assert.Equal(42, result["unknown"]!["value"]!.GetValue<int>());
        Assert.Single(result["hooks"]!["PreToolUse"]!.AsArray());
    }

    [Theory]
    [InlineData(ActivityHookChangeKind.Install)]
    [InlineData(ActivityHookChangeKind.Uninstall)]
    public void AnEditThatWouldRenumberAnotherHandlerRejectsTheWholePreview(ActivityHookChangeKind kind)
    {
        var manager = CreateManager();
        var root = JsonNode.Parse(manager.PlanInstall().ProposedContent)!;
        var handlers = root["hooks"]!["Stop"]![0]!["hooks"]!.AsArray();
        if (kind == ActivityHookChangeKind.Install) handlers.Add(handlers[0]!.DeepClone());
        handlers.Add(JsonNode.Parse("""{"type":"command","command":"other"}"""));
        Directory.CreateDirectory(_directory);
        var original = root.ToJsonString();
        File.WriteAllText(HooksPath, original);

        var plan = kind == ActivityHookChangeKind.Install ? manager.PlanInstall() : manager.PlanUninstall();
        Assert.NotNull(plan.Error);
        Assert.False(plan.HasChanges);
        Assert.Equal(original, plan.ProposedContent);
        Assert.Throws<HookPositionConflictException>(() => manager.Apply(plan));
        Assert.Throws<HookPositionConflictException>(() => CodexActivityHookSetupService.PrepareChange(manager, kind));
        Assert.Equal(original, File.ReadAllText(HooksPath));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void UpgradeRetainsTheFirstSlotWhenRemovingItWouldRenumberAnotherCommand(
        bool other, bool separate, bool currentFirst)
    {
        var manager = CreateManager();
        var root = JsonNode.Parse(manager.PlanInstall().ProposedContent)!;
        var groups = root["hooks"]!["Stop"]!.AsArray();
        var handlers = groups[0]!["hooks"]!.AsArray();
        var current = handlers[0]!.DeepClone();
        handlers[0] = CodexActivityHookDefinition.BeforeAtomicState.CreateHandler("Stop");
        if (other) handlers.Add(JsonNode.Parse("""{"type":"command","command":"other"}"""));
        if (separate)
            groups.Insert(currentFirst ? 0 : 1, new JsonObject { ["hooks"] = new JsonArray(current) });
        else
            handlers.Add(current);
        Directory.CreateDirectory(_directory);
        File.WriteAllText(HooksPath, root.ToJsonString());

        var plan = manager.PlanInstall();
        Assert.Null(plan.Error);
        Assert.True(plan.HasChanges);
        manager.Apply(plan);
        Assert.False(manager.PlanInstall().HasChanges);

        handlers[0] = CodexActivityHookDefinition.CreateCurrentHandler("Stop");
        if (!separate) handlers.RemoveAt(handlers.Count - 1);
        else if (currentFirst) groups[0]!["hooks"]!.AsArray().Clear();
        else groups.RemoveAt(1);
        Assert.True(JsonNode.DeepEquals(root, JsonNode.Parse(File.ReadAllText(HooksPath))));
    }

    [Fact]
    public void MixedGroupsAllowInPlaceUpgradesAndRemovalOfTrailingHandlers()
    {
        var manager = CreateManager();
        var root = JsonNode.Parse(manager.PlanInstall().ProposedContent)!;
        var handlers = root["hooks"]!["Stop"]![0]!["hooks"]!.AsArray();
        handlers[0] = CodexActivityHookDefinition.BeforeAtomicState.CreateHandler("Stop");
        var other = JsonNode.Parse("""{"type":"command","command":"other"}""")!;
        handlers.Add(other);
        Directory.CreateDirectory(_directory);
        File.WriteAllText(HooksPath, root.ToJsonString());
        manager.Apply(manager.PlanInstall());
        handlers[0] = CodexActivityHookDefinition.CreateCurrentHandler("Stop");
        Assert.True(JsonNode.DeepEquals(root, JsonNode.Parse(File.ReadAllText(HooksPath))));

        handlers.RemoveAt(1);
        handlers.Insert(0, other);
        handlers.Add(handlers[1]!.DeepClone());
        File.WriteAllText(HooksPath, root.ToJsonString());
        manager.Apply(manager.PlanInstall());
        handlers.RemoveAt(2);
        Assert.True(JsonNode.DeepEquals(root, JsonNode.Parse(File.ReadAllText(HooksPath))));
        var review = CodexActivityHookSetupService.PrepareChange(manager, ActivityHookChangeKind.Uninstall);
        handlers.Add(other.DeepClone());
        var edited = root.ToJsonString();
        File.WriteAllText(HooksPath, edited);
        Assert.Throws<HookPositionConflictException>(() => CodexActivityHookSetupService.ApplyChange(manager, review));
        Assert.Equal(edited, File.ReadAllText(HooksPath));

        handlers.RemoveAt(2);
        File.WriteAllText(HooksPath, root.ToJsonString());
        manager.Apply(manager.PlanUninstall());
        var remaining = JsonNode.Parse(File.ReadAllText(HooksPath))!["hooks"]!["Stop"]![0]!["hooks"]!.AsArray();
        Assert.True(JsonNode.DeepEquals(other, Assert.Single(remaining)));
    }

    [Fact]
    public void ExplicitlyDisabledHooksProduceActionableError()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(ConfigPath, "[features]\nhooks = false\n");

        var plan = CreateManager().PlanInstall();

        Assert.Contains("explicitly disabled", plan.Error, StringComparison.Ordinal);
        Assert.Equal(CodexHookConfigurationErrorKind.HooksDisabled, plan.ErrorKind);
        Assert.False(plan.HasChanges);
    }

    [Fact]
    public void UninstallRemainsAvailableWhenHooksFeatureIsDisabled()
    {
        var manager = CreateManager();
        manager.Apply(manager.PlanInstall());
        File.WriteAllText(ConfigPath, "[features]\nhooks = false\n");

        var plan = manager.PlanUninstall();
        manager.Apply(plan);

        Assert.True(plan.HasChanges);
        Assert.Null(plan.Error);
        Assert.DoesNotContain(
            CodexActivityPipeClient.DefaultPipeName,
            File.ReadAllText(HooksPath),
            StringComparison.OrdinalIgnoreCase);
    }

    private CodexHookConfigurationManager CreateManager() => new(HooksPath, ConfigPath);

    private void WriteActivityHandlers(params (string Command, int Timeout)[] handlers)
    {
        Directory.CreateDirectory(_directory);
        var hooks = new JsonObject();
        foreach (var eventName in new[] { "UserPromptSubmit", "Stop", "Interrupt", "SessionEnd" })
        {
            var groups = new JsonArray();
            foreach (var (command, timeout) in handlers)
            {
                groups.Add(new JsonObject
                {
                    ["hooks"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "command",
                        ["command"] = command,
                        ["timeout"] = timeout
                    })
                });
            }

            hooks[eventName] = groups;
        }

        File.WriteAllText(HooksPath, new JsonObject { ["hooks"] = hooks }.ToJsonString());
    }

    private string WidgetPath() => Path.Combine(
        _directory,
        "Widget's Folder",
        "StellaTide.exe");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
