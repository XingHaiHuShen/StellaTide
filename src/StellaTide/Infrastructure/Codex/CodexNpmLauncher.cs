using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace StellaTide.Infrastructure.Codex;

internal sealed class CodexNpmLauncher
{
    // Recognize the npm shim and the audited Windows spawn behavior, independent of the CLI
    // version. Review environment handling before accepting any new wrapper fingerprint.
    private const string ShimHash = "C54DB6755E710C39703F7C37512F9E35ED41042D8080558D2B84B8D2694323C3";
    private const string LauncherHash = "F9B71B1AA583CE0044F5B064997068DB96696706E1922EFF0DD071E25D9E6004";
    private readonly string _packageRoot;

    private CodexNpmLauncher(string packageRoot, string executablePath)
    {
        _packageRoot = packageRoot;
        ExecutablePath = executablePath;
    }

    internal string ExecutablePath { get; }

    internal static CodexNpmLauncher? TryResolve(string commandPath)
    {
        if (!OperatingSystem.IsWindows() ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NODE_OPTIONS")) ||
            Environment.GetEnvironmentVariable("npm_config_user_agent")?.Contains("bun/", StringComparison.Ordinal) == true ||
            Environment.GetEnvironmentVariable("npm_execpath")?.Contains("bun", StringComparison.Ordinal) == true)
        {
            return null;
        }

        return TryResolve(commandPath, RuntimeInformation.OSArchitecture, LauncherHash);
    }

    internal static CodexNpmLauncher? TryResolve(string commandPath, Architecture architecture, string launcherHash)
    {
        if (architecture is not (Architecture.X64 or Architecture.Arm64) ||
            !Path.IsPathFullyQualified(commandPath) || commandPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(commandPath), "codex.cmd", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var cpu = architecture == Architecture.X64 ? "x64" : "arm64";
        var target = architecture == Architecture.X64 ? "x86_64-pc-windows-msvc" : "aarch64-pc-windows-msvc";
        var alias = $"codex-win32-{cpu}";
        try
        {
            var prefix = Directory.GetParent(commandPath)!;
            for (var dir = prefix; dir is not null; dir = dir.Parent)
            {
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    dir.Name.Equals(".bun", StringComparison.OrdinalIgnoreCase) ||
                    dir.Name.Equals("packages", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }

            if (File.Exists(Path.Combine(prefix.FullName, "node_modules", ".modules.yaml")) ||
                Fingerprint(Child(prefix.FullName, "codex.cmd")) != ShimHash)
            {
                return null;
            }

            var root = Child(prefix.FullName, "node_modules", "@openai", "codex");
            if (Fingerprint(Child(root, "bin", "codex.js")) != launcherHash)
            {
                return null;
            }

            var platform = Child(root, "node_modules", "@openai", alias);
            var vendor = Child(platform, "vendor", target);
            var package = JsonElement.Parse(ReadSmallFile(Child(root, "package.json")));
            var dependency = JsonElement.Parse(ReadSmallFile(Child(platform, "package.json")));
            var layout = JsonElement.Parse(ReadSmallFile(Child(vendor, "codex-package.json")));
            var version = package.GetProperty("version").GetString();
            var platformVersion = $"{version}-win32-{cpu}";
            if (!Version.TryParse(version, out _) || !package.GetProperty("name").ValueEquals("@openai/codex") ||
                !package.GetProperty("bin").GetProperty("codex").ValueEquals("bin/codex.js") ||
                !package.GetProperty("optionalDependencies").GetProperty($"@openai/{alias}").ValueEquals($"npm:@openai/codex@{platformVersion}") ||
                !dependency.GetProperty("name").ValueEquals("@openai/codex") ||
                !dependency.GetProperty("version").ValueEquals(platformVersion) ||
                !MatchesSingleValue(dependency.GetProperty("os"), "win32") ||
                !MatchesSingleValue(dependency.GetProperty("cpu"), cpu) ||
                !layout.GetProperty("layoutVersion").TryGetInt32(out var format) || format != 1 ||
                !layout.GetProperty("version").ValueEquals(version) || !layout.GetProperty("target").ValueEquals(target) ||
                !layout.GetProperty("variant").ValueEquals("codex") || !layout.GetProperty("entrypoint").ValueEquals("bin/codex.exe") ||
                !layout.GetProperty("resourcesDir").ValueEquals("codex-resources") || !layout.GetProperty("pathDir").ValueEquals("codex-path"))
            {
                return null;
            }

            var executable = Child(vendor, "bin", "codex.exe");
            return new FileInfo(executable).Length > 0 &&
                   File.Exists(Child(vendor, "bin", "codex-code-mode-host.exe")) &&
                   File.Exists(Child(vendor, "codex-path", "rg.exe")) &&
                   File.Exists(Child(vendor, "codex-resources", "codex-command-runner.exe")) &&
                   File.Exists(Child(vendor, "codex-resources", "codex-windows-sandbox-setup.exe"))
                ? new CodexNpmLauncher(root, executable)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // Missing, changing or unfamiliar packages should keep using their original shim.
            return null;
        }
    }

    internal void ApplyEnvironment(ProcessStartInfo info)
    {
        var env = info.Environment;
        env["CODEX_MANAGED_PACKAGE_ROOT"] = _packageRoot;
        env["CODEX_MANAGED_BY_NPM"] = "1";
        env.Remove("CODEX_MANAGED_BY_BUN");
        env.Remove("CODEX_MANAGED_BY_PNPM");
        env.Remove("CODEX_MANAGED_BY_VITE_PLUS");
        env.Remove("OSC7577_TOKEN");
        env.Remove("PROGRAM_RESUME_TOKEN");
    }

    private static bool MatchesSingleValue(JsonElement array, string value) =>
        array.GetArrayLength() == 1 && array[0].ValueEquals(value);

    private static string Fingerprint(string path) => Convert.ToHexString(SHA256.HashData(ReadSmallFile(path)));

    private static byte[] ReadSmallFile(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > 16 * 1024)
        {
            throw new IOException("Unexpected Codex launcher or manifest size.");
        }
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static string Child(string parent, params ReadOnlySpan<string> components)
    {
        foreach (var name in components)
        {
            parent = Path.Combine(parent, name);
            if (File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException("Linked Codex package.");
            }
        }
        return parent;
    }
}
