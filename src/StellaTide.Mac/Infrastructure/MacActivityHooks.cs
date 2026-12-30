using System.Text.Json;
using System.Text.Json.Nodes;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Codex.Hooks;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Infrastructure;

internal sealed class MacActivityHooks(string codexHome, string appExecutable, ICodexAppServerSession session)
    : IActivityHookSetupService
{
    private const string Lifecycle = " --activity-hook";
    private const string Permission = " --activity-permission";
    private const int TimeoutSeconds = 3;
    private readonly MacHookFiles _files = new(codexHome);
    private readonly CodexHookDefinition _definition = ValidExecutable(appExecutable)
        ? new(Quote(appExecutable) + Lifecycle, Quote(appExecutable) + Permission, TimeoutSeconds)
        : new("", "", TimeoutSeconds);
    private bool ValidLocation => _definition.Command.Length > 0;
    private Review? _pending;

    // Retain only reviewed commands and fingerprints between preview and confirmation.
    private sealed record Review(ActivityHookChangePreview Preview, MacHookFiles.Version Version);

    public async Task<ActivityHookSetupStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MacHookFiles.Version version;
        try
        {
            var files = _files.Read();
            version = files.Fingerprint;
            var (edit, conflict) = Edit(files.Hooks, install: ValidLocation);
            var installed = edit.HasRecognizedHandlers;
            if (!ValidLocation) return new(ActivityHookSetupState.Error, "unsafeLocation", installed);
            if (files.Disabled) return new(ActivityHookSetupState.HooksDisabled, HasInstalledHandlers: installed);
            if (conflict) return new(ActivityHookSetupState.Error, "hookConflict", installed);
            if (edit.HasChanges)
                return new(installed ? ActivityHookSetupState.UpdateRequired : ActivityHookSetupState.NotInstalled,
                    HasInstalledHandlers: installed);
        }
        catch (Exception error) when (IsConfigurationError(error))
        {
            return new(ActivityHookSetupState.Error);
        }

        try
        {
            var result = await session.RequestOptionalAsync("hooks/list",
                new { cwds = new[] { codexHome } }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _files.EnsureUnchanged(version);
            var trust = new CodexHookTrust(_definition, _files.HooksPath);
            var evaluation = trust.ParseLifecycle(result);
            if (evaluation == CodexHookTrustEvaluation.Active)
                evaluation = trust.ParsePermission(result);
            // Mac starts local recovery only after all five commands are enabled and trusted.
            return new(evaluation switch
            {
                CodexHookTrustEvaluation.Active => ActivityHookSetupState.Active,
                CodexHookTrustEvaluation.ApprovalRequired => ActivityHookSetupState.ApprovalRequired,
                CodexHookTrustEvaluation.Modified => ActivityHookSetupState.Modified,
                _ => ActivityHookSetupState.InstalledStatusUnavailable
            }, HasInstalledHandlers: true)
            {
                PreserveRecoveryCursor = evaluation == CodexHookTrustEvaluation.Unavailable
            };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(ActivityHookSetupState.InstalledStatusUnavailable, HasInstalledHandlers: true);
        }
    }

    public ActivityHookChangePreview PrepareChange(ActivityHookChangeKind kind)
    {
        Interlocked.Exchange(ref _pending, null);
        var files = _files.Read();
        var edit = Plan(files, kind);
        var summary = string.Join("\n\n", edit.Changes.GroupBy(change => (change.Added, change.Command))
            .Select(group => $"{(group.Key.Added ? "+" : "-")} {string.Join(", ", group.Select(item => item.EventName))}" +
                $" ({TimeoutSeconds}s)\n{group.Key.Command}"));
        var preview = new ActivityHookChangePreview(kind, edit.HasChanges, summary);
        Interlocked.Exchange(ref _pending, new(preview, files.Fingerprint));
        return preview;
    }

    public void ApplyChange(ActivityHookChangePreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var review = Interlocked.Exchange(ref _pending, null);
        if (review is null || !ReferenceEquals(review.Preview, preview))
            throw new InvalidOperationException("Review the proposed hooks again.");
        var files = _files.Read();
        if (files.Fingerprint != review.Version)
            throw new InvalidOperationException("Codex configuration changed after the preview.");
        if (Plan(files, preview.Kind).HasChanges) _files.Write(files);
    }

    private CodexHookEdit Plan(MacHookFiles.Snapshot files, ActivityHookChangeKind kind)
    {
        if (kind is not (ActivityHookChangeKind.Install or ActivityHookChangeKind.Uninstall))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (kind == ActivityHookChangeKind.Install && (!ValidLocation || files.Disabled))
            throw new InvalidOperationException("Hook installation is unavailable.");
        var (edit, conflict) = Edit(files.Hooks, kind == ActivityHookChangeKind.Install);
        if (conflict) throw new InvalidOperationException("A custom group contains the same hook.");
        return edit;
    }

    private (CodexHookEdit Edit, bool Conflict) Edit(JsonObject root, bool install)
    {
        var conflict = false;
        var edit = CodexHookConfiguration.Edit(root, _definition, install, ManagedGroup, PreviousCommand);
        return (edit, conflict);

        bool ManagedGroup(string name, JsonObject group)
        {
            var handlers = group["hooks"]!.AsArray();
            var standalone = group.Count == 1 && handlers.Count == 1;
            // Codex ignores matcher for these lifecycle events except SessionEnd.
            // An equivalent custom command would make hooks/list ambiguous.
            var restricted = (name is "SessionEnd" or CodexHookDefinition.PermissionEvent) &&
                group["matcher"]?.GetValue<string>() is not (null or "" or "*");
            if (install && !restricted &&
                (!standalone || !JsonNode.DeepEquals(handlers[0], _definition.CreateHandler(name))) &&
                handlers.Any(handler => handler!["type"]!.GetValue<string>() == "command" &&
                    handler["command"]!.GetValue<string>() == _definition.CommandFor(name) &&
                    handler["timeout"]?.GetValue<ulong>() == TimeoutSeconds &&
                    handler["async"]?.GetValueKind() != JsonValueKind.True))
                conflict = true;
            return standalone;
        }
    }

    // Recognize a moved installation only by round-tripping the complete quoted command.
    // Additional arguments, shell fragments, customized groups or timeouts stay untouched.
    private static bool PreviousCommand(string name, string command)
    {
        var option = name == CodexHookDefinition.PermissionEvent ? Permission : Lifecycle;
        if (!command.StartsWith("'/", StringComparison.Ordinal) ||
            !command.EndsWith("'" + option, StringComparison.Ordinal)) return false;
        var path = command[1..^(option.Length + 1)].Replace("'\\''", "'", StringComparison.Ordinal);
        return ValidExecutable(path) && Quote(path) + option == command;
    }

    private static string Quote(string path) => "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static bool ValidExecutable(string path) =>
        path.StartsWith('/') && path.EndsWith("/StellaTide.app/" + MacBundleVerifier.Executable, StringComparison.Ordinal) &&
        !path.Any(char.IsControl) && !path.Contains('\u2028') && !path.Contains('\u2029') &&
        !path.Split('/').Skip(1).Any(part => part is "" or "." or ".." ||
            part.Equals("AppTranslocation", StringComparison.OrdinalIgnoreCase));

    private static bool IsConfigurationError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
            or JsonException or InvalidDataException or NotSupportedException;
}
