using System.Runtime.InteropServices;

namespace StellaTide.MacCheck;

internal enum CliSource { Missing, Override, Home, Homebrew, Local, Path }

internal sealed record CliLocation(CliSource Source, string? Executable, bool OnPath, bool Multiple);

internal static class CliLocator
{
    internal static CliLocation Find() => Find(null);

    internal static CliLocation Find(string? selected) => Find(
        selected ?? Environment.GetEnvironmentVariable("STELLATIDE_CODEX_PATH"),
        Environment.GetEnvironmentVariable("PATH"),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ResolveExecutable);

    internal static CliLocation Find(string? configured, string? path, string home, Func<string, string?> resolve)
    {
        var source = CliSource.Missing;
        string? selected = null;
        string? target = null;
        var onPath = false;
        var multiple = false;
        if (configured is not null)
        {
            if (!IsAbsolute(configured) || resolve(configured) is not { } resolved)
            {
                return new(CliSource.Override, null, false, false);
            }
            source = CliSource.Override;
            selected = configured;
            target = resolved;
        }

        var known = new Dictionary<string, CliSource>(StringComparer.Ordinal);
        if (IsAbsolute(home))
        {
            known[home.TrimEnd('/') + "/.local/bin/codex"] = CliSource.Home;
        }
        known["/opt/homebrew/bin/codex"] = CliSource.Homebrew;
        known["/usr/local/bin/codex"] = CliSource.Local;
        if (IsAbsolute(home))
        {
            known[home.TrimEnd('/') + "/.npm-global/bin/codex"] = CliSource.Home;
        }

        var entries = (path ?? string.Empty).Split(':').Where(IsAbsolute)
            .Select(directory => directory.TrimEnd('/') + "/codex").ToArray();
        foreach (var entry in entries.Concat(known.Keys).Distinct(StringComparer.Ordinal))
        {
            // Keep the launcher path (npm may need node beside it), comparing symlink targets only for identity.
            var identity = entry == configured ? target : resolve(entry);
            if (identity is null)
            {
                continue;
            }
            if (selected is null)
            {
                selected = entry;
                source = known.GetValueOrDefault(entry, CliSource.Path);
                target = identity;
            }
            multiple |= identity != target;
            onPath |= identity == target && entries.Contains(entry, StringComparer.Ordinal);
        }
        return new(source, selected, onPath, multiple);
    }

    // Use Unix syntax even in Windows fixtures. The confirmation prompt must
    // show the actual executable without line breaks or direction overrides.
    private static bool IsAbsolute(string value) =>
        value.StartsWith('/') &&
        !value.Any(c => char.IsControl(c) || c is ':' or ';' or '$' or '`' or '|' or '<' or '>' or
            >= '\u2028' and <= '\u202e' or >= '\u2066' and <= '\u2069') &&
        !value.Split('/').Any(segment => segment is "." or "..");

    private static string? ResolveExecutable(string path)
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists(path))
        {
            return null;
        }
        try
        {
            var file = File.ResolveLinkTarget(path, returnFinalTarget: true) as FileInfo ?? new FileInfo(path);
            return file is { Exists: true, Length: > 0 } && Access(path, 1 /* X_OK */) == 0
                ? file.FullName : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    // A Unix execute bit for a different user doesn't grant this user permission.
    [DllImport("libc", EntryPoint = "access", ExactSpelling = true,
        CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Access(string path, int mode);
}
