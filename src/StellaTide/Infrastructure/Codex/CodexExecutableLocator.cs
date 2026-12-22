using System.IO;

namespace StellaTide.Infrastructure.Codex;

internal static class CodexExecutableLocator
{
    internal const string OverrideVariable = "STELLATIDE_CODEX_PATH";
    internal static string ManagedBin => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAI", "Codex", "bin");
    internal static string NpmCommand => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "codex.cmd");

    public static string Resolve() => Resolve(out _);

    internal static string Resolve(out bool autoDetected)
    {
        var configuredPath = Environment.GetEnvironmentVariable(OverrideVariable);
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            autoDetected = false;
            var expandedPath = Environment.ExpandEnvironmentVariables(configuredPath.Trim().Trim('"'));
            var managedBin = ManagedBin;
            if (Path.GetFullPath(expandedPath).StartsWith(managedBin + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                var current = ResolveManagedInstallation(managedBin);
                if (current is not null)
                {
                    return current;
                }
            }
            if (!File.Exists(expandedPath))
            {
                throw new FileNotFoundException(
                    $"The Codex executable configured in {OverrideVariable} does not exist.",
                    expandedPath);
            }

            return Path.GetFullPath(expandedPath);
        }

        autoDetected = true;
        return Candidates(NpmCommand, Environment.GetEnvironmentVariable("PATH")).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException(
                "Codex CLI was not found. Install Codex and ensure codex.cmd is available on PATH.");
    }

    // Count distinct command paths, not versions. A launcher can target the
    // same native installation as a second entry. Never start the alternatives.
    internal static bool HasOtherCommand(string selected, string npm, string? path)
    {
        foreach (var candidate in Candidates(npm, path))
        {
            // Do not contact extra network shares just to look for alternatives.
            if (!candidate.StartsWith(@"\\", StringComparison.Ordinal) &&
                !candidate.StartsWith("//", StringComparison.Ordinal) && File.Exists(candidate) &&
                !Path.GetFullPath(candidate).Equals(selected, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static IEnumerable<string> Candidates(string npm, string? path)
    {
        yield return npm;
        var directories = (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var candidate in new[] { "codex.cmd", "codex.exe", "codex.bat" })
        {
            foreach (var rawDirectory in directories)
            {
                // File.Exists skips malformed and inaccessible paths.
                yield return Path.Combine(rawDirectory.Trim().Trim('"'), candidate);
            }
        }
    }

    internal static string? ResolveManagedInstallation(string binDirectory) => Directory.Exists(binDirectory)
        ? Directory.EnumerateDirectories(binDirectory)
            .Select(directory => Path.Combine(directory, "codex.exe"))
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault()
        : null;
}
