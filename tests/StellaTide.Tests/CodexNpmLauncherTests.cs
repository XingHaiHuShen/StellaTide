using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Tests;

public sealed class CodexNpmLauncherTests : IDisposable
{
    private const string Shim = """
        @ECHO off
        GOTO start
        :find_dp0
        SET dp0=%~dp0
        EXIT /b
        :start
        SETLOCAL
        CALL :find_dp0

        IF EXIST "%dp0%\node.exe" (
          SET "_prog=%dp0%\node.exe"
        ) ELSE (
          SET "_prog=node"
          SET PATHEXT=%PATHEXT:;.JS;=;%
        )

        endLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & "%_prog%"  "%dp0%\node_modules\@openai\codex\bin\codex.js" %*
        """;
    private static readonly string FixtureHash = Convert.ToHexString(SHA256.HashData("// fixture"u8));
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("StellaTide.Tests.Npm.");
    private string Prefix => Path.Combine(_directory.FullName, "安装 目录");
    private string Command => Path.Combine(Prefix, "codex.cmd");
    private string Root => Path.Combine(Prefix, "node_modules", "@openai", "codex");
    private string Script => Path.Combine(Root, "bin", "codex.js");

    public void Dispose() => _directory.Delete(recursive: true);

    [Theory]
    [InlineData(Architecture.X64, "x64", "x86_64-pc-windows-msvc")]
    [InlineData(Architecture.Arm64, "arm64", "aarch64-pc-windows-msvc")]
    public void ResolvesMatchingPackageAndMirrorsTheNpmChildEnvironment(Architecture architecture, string cpu, string target)
    {
        var vendor = Install(cpu, target);
        var launcher = Assert.IsType<CodexNpmLauncher>(CodexNpmLauncher.TryResolve(Command, architecture, FixtureHash));
        Assert.Equal(Path.Combine(vendor, "bin", "codex.exe"), launcher.ExecutablePath);

        var info = new ProcessStartInfo();
        var env = info.Environment;
        env.Clear();
        env["PATH"] = "original";
        env["HTTPS_PROXY"] = "http://localhost:1234";
        env["CODEX_MANAGED_BY_NPM"] = "0";
        env["CODEX_MANAGED_PACKAGE_ROOT"] = "stale";
        foreach (var key in new[] { "CODEX_MANAGED_BY_BUN", "CODEX_MANAGED_BY_PNPM", "CODEX_MANAGED_BY_VITE_PLUS",
            "OSC7577_TOKEN", "PROGRAM_RESUME_TOKEN" })
        {
            env[key] = "fixture";
        }
        launcher.ApplyEnvironment(info);
        Assert.Equal(4, env.Count);
        Assert.Equal("original", env["PATH"]);
        Assert.Equal("http://localhost:1234", env["HTTPS_PROXY"]);
        Assert.Equal("1", env["CODEX_MANAGED_BY_NPM"]);
        Assert.Equal(Root, env["CODEX_MANAGED_PACKAGE_ROOT"]);
    }

    [Fact]
    public void CustomWrappersAndUnsupportedPlatformsKeepTheOriginalCommand()
    {
        Install();
        Assert.Null(CodexNpmLauncher.TryResolve(Command));
        Assert.Null(CodexNpmLauncher.TryResolve(Command, Architecture.Arm64, FixtureHash));
        Assert.Null(CodexNpmLauncher.TryResolve(Command, Architecture.X86, FixtureHash));
        Assert.Null(CodexNpmLauncher.TryResolve("codex.cmd", Architecture.X64, FixtureHash));
        File.AppendAllText(Script, "\n// custom");
        Assert.Null(Resolve());
        File.WriteAllText(Script, "// fixture");
        File.AppendAllText(Command, "REM custom\r\n");
        Assert.Null(Resolve());
    }

    [Theory]
    [InlineData("package.json", "0.200.1", "0.200.2")]
    [InlineData("package.json", "bin/codex.js", "custom.js")]
    [InlineData("package.json", "npm:@openai/codex", "npm:other")]
    [InlineData("platform", "0.200.1", "0.200.2")]
    [InlineData("platform", "win32", "linux")]
    [InlineData("layout", "layoutVersion\":1", "layoutVersion\":2")]
    [InlineData("layout", "0.200.1", "0.200.2")]
    [InlineData("layout", "bin/codex.exe", "../codex.exe")]
    [InlineData("layout", "codex-path", "unknown")]
    [InlineData("layout", "{", "[")]
    public void RejectsMismatchedAndMalformedMetadata(string manifest, string before, string after)
    {
        var vendor = Install();
        var file = manifest switch
        {
            "platform" => Path.Combine(vendor, "..", "..", "package.json"),
            "layout" => Path.Combine(vendor, "codex-package.json"),
            _ => Path.Combine(Root, "package.json")
        };
        var text = File.ReadAllText(file);
        File.WriteAllText(file, text.Replace(before, after, StringComparison.Ordinal));
        Assert.Null(Resolve());
    }

    [Fact]
    public void MissingFilesAndOtherPackageManagersKeepTheOriginalCommand()
    {
        Assert.Null(Resolve());
        var vendor = Install();
        var rg = Path.Combine(vendor, "codex-path", "rg.exe");
        File.Move(rg, rg + ".old");
        Assert.Null(Resolve());
        File.Move(rg + ".old", rg);
        File.WriteAllText(Path.Combine(Prefix, "node_modules", ".modules.yaml"), "pnpm");
        Assert.Null(Resolve());
    }

    private CodexNpmLauncher? Resolve() => CodexNpmLauncher.TryResolve(Command, Architecture.X64, FixtureHash);

    private string Install(string cpu = "x64", string target = "x86_64-pc-windows-msvc")
    {
        var platform = Path.Combine(Root, "node_modules", "@openai", $"codex-win32-{cpu}");
        var vendor = Path.Combine(platform, "vendor", target);
        Directory.CreateDirectory(Path.Combine(Root, "bin"));
        File.WriteAllText(Command, Shim.ReplaceLineEndings("\r\n") + "\r\n");
        File.WriteAllText(Script, "// fixture");
        File.WriteAllText(Path.Combine(Root, "package.json"), $$$"""
            {"name":"@openai/codex","version":"0.200.1","bin":{"codex":"bin/codex.js"},
             "optionalDependencies":{"@openai/codex-win32-{{{cpu}}}":"npm:@openai/codex@0.200.1-win32-{{{cpu}}}"}}
            """);
        Directory.CreateDirectory(vendor);
        File.WriteAllText(Path.Combine(platform, "package.json"), $$"""
            {"name":"@openai/codex","version":"0.200.1-win32-{{cpu}}","os":["win32"],"cpu":["{{cpu}}"]}
            """);
        File.WriteAllText(Path.Combine(vendor, "codex-package.json"), $$"""
            {"layoutVersion":1,"version":"0.200.1","target":"{{target}}","variant":"codex",
             "entrypoint":"bin/codex.exe","resourcesDir":"codex-resources","pathDir":"codex-path"}
            """);
        foreach (var file in new[] { "bin/codex.exe", "bin/codex-code-mode-host.exe", "codex-path/rg.exe",
            "codex-resources/codex-command-runner.exe", "codex-resources/codex-windows-sandbox-setup.exe" })
        {
            var path = Path.Combine(vendor, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "fixture");
        }
        return vendor;
    }
}
