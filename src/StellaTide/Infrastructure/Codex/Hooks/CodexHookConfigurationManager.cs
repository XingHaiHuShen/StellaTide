using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Codex.Hooks;

public sealed class CodexHookConfigurationManager
{
    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _hooksPath;
    private readonly string _configPath;

    public CodexHookConfigurationManager(string? hooksPath = null, string? configPath = null)
    {
        var codexHome = CodexHomeDirectory.Resolve();
        _hooksPath = hooksPath ?? Path.Combine(codexHome, "hooks.json");
        _configPath = configPath ?? Path.Combine(codexHome, "config.toml");
    }

    public CodexHookConfigurationPlan PlanInstall() => GetFeatureError() ?? PlanChange(install: true);

    public CodexHookConfigurationPlan PlanUninstall() => PlanChange(install: false);

    public void Apply(CodexHookConfigurationPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        plan.EnsureValid();

        if (!plan.HasChanges)
        {
            return;
        }

        var exists = File.Exists(_hooksPath);
        var currentContent = exists ? File.ReadAllText(_hooksPath) : null;
        if (exists != plan.OriginalExisted ||
            !string.Equals(currentContent, plan.OriginalContent, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Codex hooks.json changed after the preview. Review the new file and try again.");
        }

        var directory = Path.GetDirectoryName(_hooksPath)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(_hooksPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, plan.ProposedContent, new UTF8Encoding(false));
            File.Move(temporaryPath, _hooksPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    internal string HooksPath => _hooksPath;

    private CodexHookConfigurationPlan PlanChange(bool install)
    {
        var originalExisted = File.Exists(_hooksPath);
        string? originalContent = null;
        JsonObject root;
        CodexHookEdit edit;
        try
        {
            if (originalExisted)
            {
                originalContent = File.ReadAllText(_hooksPath);
                root = JsonNode.Parse(originalContent,
                    documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false })
                    as JsonObject ?? throw new JsonException("The root value is not an object.");
            }
            else
            {
                root = new JsonObject();
            }
            edit = CodexHookConfiguration.Edit(root, CodexActivityHookDefinition.Current, install,
                IsManagedGroup, CodexActivityHookDefinition.IsPreviousCommand);
        }
        catch (HookPositionConflictException conflict)
        {
            return ErrorPlan(conflict.Message, CodexHookConfigurationErrorKind.InvalidConfiguration,
                originalExisted, originalContent, conflict);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return ErrorPlan(
                $"Cannot safely modify '{_hooksPath}': {ex.Message}",
                CodexHookConfigurationErrorKind.InvalidConfiguration,
                originalExisted,
                originalContent, ex);
        }

        if (!edit.HasChanges)
        {
            return NoChangePlan(originalExisted, originalContent, edit.HasRecognizedHandlers);
        }

        var proposedContent = root.ToJsonString(IndentedJson) + Environment.NewLine;
        return new CodexHookConfigurationPlan(
            hasChanges: true,
            proposedContent,
            error: null,
            originalExisted,
            originalContent,
            CodexHookConfigurationErrorKind.None,
            edit.HasRecognizedHandlers)
        {
            PermissionOnlyUpdate = install && edit.PermissionOnlyUpdate
        };
    }

    private CodexHookConfigurationPlan? GetFeatureError()
    {
        try
        {
            if (!File.Exists(_configPath))
            {
                return null;
            }

            if (CodexHookConfiguration.Disabled(File.ReadLines(_configPath)))
            {
                return ErrorPlan("Codex hooks are explicitly disabled in [features]. " +
                    "Set 'hooks = true' yourself before installing activity hooks.",
                    CodexHookConfigurationErrorKind.HooksDisabled);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ErrorPlan($"Cannot verify whether Codex hooks are enabled in '{_configPath}': {ex.Message}",
                CodexHookConfigurationErrorKind.InvalidConfiguration, cause: ex);
        }
    }

    private static bool IsManagedGroup(string _, JsonObject group) =>
        group.Count == 1 && group.ContainsKey("hooks");

    private static CodexHookConfigurationPlan NoChangePlan(
        bool originalExisted,
        string? originalContent,
        bool hasRecognizedHandlers = false) =>
        new(
            hasChanges: false,
            proposedContent: originalContent ?? string.Empty,
            error: null,
            originalExisted,
            originalContent,
            CodexHookConfigurationErrorKind.None,
            hasRecognizedHandlers);

    private static CodexHookConfigurationPlan ErrorPlan(
        string error,
        CodexHookConfigurationErrorKind errorKind,
        bool originalExisted = false,
        string? originalContent = null,
        Exception? cause = null) =>
        new(
            hasChanges: false,
            proposedContent: originalContent ?? string.Empty,
            error,
            originalExisted,
            originalContent,
            errorKind,
            hasRecognizedHandlers: cause is HookPositionConflictException)
        {
            // Windows sharing and byte-range lock violations are transient.
            IsFileLocked = cause is IOException && (cause.HResult & 0xFFFF) is 32 or 33,
            HasPositionConflict = cause is HookPositionConflictException,
            PermissionOnlyUpdate = cause is HookPositionConflictException { PermissionOnlyUpdate: true }
        };
}

public enum CodexHookConfigurationErrorKind
{
    None,
    HooksDisabled,
    InvalidConfiguration
}

public sealed class CodexHookConfigurationPlan
{
    internal CodexHookConfigurationPlan(
        bool hasChanges,
        string proposedContent,
        string? error,
        bool originalExisted,
        string? originalContent,
        CodexHookConfigurationErrorKind errorKind,
        bool hasRecognizedHandlers)
    {
        HasChanges = hasChanges;
        ProposedContent = proposedContent;
        Error = error;
        OriginalExisted = originalExisted;
        OriginalContent = originalContent;
        ErrorKind = errorKind;
        HasRecognizedHandlers = hasRecognizedHandlers;
    }

    public bool HasChanges { get; }

    public string ProposedContent { get; }

    public string? Error { get; }

    public CodexHookConfigurationErrorKind ErrorKind { get; }

    public bool HasRecognizedHandlers { get; }

    internal bool PermissionOnlyUpdate { get; init; }

    internal bool IsFileLocked { get; init; }

    internal bool HasPositionConflict { get; init; }

    internal void EnsureValid()
    {
        if (HasPositionConflict) throw new HookPositionConflictException();
        if (Error is not null) throw new InvalidOperationException(Error);
    }

    internal bool OriginalExisted { get; }

    internal string? OriginalContent { get; }
}
