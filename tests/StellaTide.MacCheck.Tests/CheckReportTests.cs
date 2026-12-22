using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StellaTide.MacCheck.Tests;

public sealed class CheckReportTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("StellaTide.MacCheck.");
    private static readonly CheckReport Ready = CodexProbeTests.Initial with
    {
        Stage = CheckStage.Quota, Result = CheckResult.Ready, CliVersion = new Version(0, 100, 1),
        InitializeMs = 20, QuotaMs = 303, Weekly = true, ResetTime = true
    };

    public void Dispose()
    {
        foreach (var file in _folder.EnumerateFiles("*.json")) file.Delete();
        _folder.Delete();
    }

    // Run the same prompts and offline reader in isolated processes so tests
    // never redirect the test runner's console or use a real Codex installation.
    private static async Task<string> RunAsync(ProcessStartInfo start, string input, int expectedExit)
    {
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(string.Empty, await errors);
        Assert.Equal(expectedExit, process.ExitCode);
        return await output;
    }

    [Theory]
    [InlineData("cancel", "\n", false)]
    [InlineData("cancel", "n\n", false)]
    [InlineData("weekly", "y\n\n", true)]
    [InlineData("weekly", "y\n", true)]
    public async Task DefaultsToNoAtBothPrompts(string mode, string input, bool queried)
    {
        var output = await RunAsync(FakeCli.Launch("session", _folder.FullName, mode), input, 0);
        Assert.Equal(queried, output.Contains("Quota.Ready", StringComparison.Ordinal));
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Theory]
    [InlineData("weekly", "y\ny\n", "Quota.Ready", 0)]
    [InlineData("network", "y\ny\n", "Quota.Network", 1)]
    [InlineData("missing", "y\n", "Locate.Missing", 1)]
    public async Task OnlyThePreviewReachesTheOfflineReader(string mode, string input, string result, int code)
    {
        var output = await RunAsync(FakeCli.Launch("session", _folder.FullName, mode), input, code);
        var file = Assert.Single(_folder.GetFiles("StellaTide-MacCheck-*.json"));
        var json = File.ReadAllText(file.FullName).TrimEnd();
        Assert.Contains(json, output);
        Assert.DoesNotContain(FakeCli.Marker, json);
        var inspected = await RunAsync(FakeCli.Launch("--inspect", file.FullName), "", 0);
        Assert.Contains(result, inspected);
        Assert.Contains(json, inspected);
        Assert.DoesNotContain(FakeCli.Marker, inspected);
    }

    [Fact]
    public async Task FailedWritesAndMalformedFilesDoNotPrintThePrivatePathOrContents()
    {
        string target = Path.Combine(_folder.FullName, FakeCli.Marker + ".json");
        File.WriteAllText(target, FakeCli.Marker);
        var save = await RunAsync(FakeCli.Launch("session", target, "missing"), "y\n", 2);
        Assert.Contains("SAVE_ERROR", save);
        Assert.DoesNotContain(FakeCli.Marker, save);
        var inspected = await RunAsync(FakeCli.Launch("--inspect", target), "", 2);
        Assert.DoesNotContain(FakeCli.Marker, inspected);
        Assert.Equal(FakeCli.Marker, File.ReadAllText(target));
    }

    [Fact]
    public void ExportIsOptInAndWritesOnlyTheApprovedPreviewToNewFiles()
    {
        string preview = Ready.ToJson();
        Assert.Empty(_folder.GetFileSystemInfos());
        string first = Path.Combine(_folder.FullName, Ready.Save(_folder.FullName));
        string second = Path.Combine(_folder.FullName, Ready.Save(_folder.FullName));
        Assert.NotEqual(first, second);
        Assert.Equal(preview, File.ReadAllText(first).TrimEnd());
        Assert.Equal(Ready, CheckReport.Read(first));
        Assert.Equal(Ready, CheckReport.Read(second));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(first));
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("override")]
    public void DiscoveryFailuresAreShareableWithoutAPath(string source)
    {
        var location = new CliLocation(source == "missing" ? CliSource.Missing : CliSource.Override, null, false, false);
        var report = CheckReport.For(location);
        Assert.Equal(source == "missing" ? CheckResult.Missing : CheckResult.InvalidOverride, report.Result);
        Assert.Equal(report, CheckReport.Read(Path.Combine(_folder.FullName, report.Save(_folder.FullName))));
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("wrong-type")]
    [InlineData("duplicate")]
    [InlineData("oversize")]
    [InlineData("status")]
    [InlineData("mismatch")]
    [InlineData("format")]
    [InlineData("version")]
    [InlineData("truncated")]
    public void ViewerRejectsInvalidOrUnexpectedReportContent(string scenario)
    {
        var json = JsonNode.Parse(Ready.ToJson())!.AsObject();
        switch (scenario)
        {
            case "extra": json["path"] = FakeCli.Marker; break;
            case "missing": json.Remove("resetTime"); break;
            case "wrong-type": json["quotaMs"] = FakeCli.Marker; break;
            case "status": json["result"] = 1; break;
            case "mismatch": json["stage"] = "Locate"; break;
            case "format": json["format"] = "StellaTide.MacCheck/unknown/3"; break;
            case "version": json["cliVersion"] = FakeCli.Marker; break;
        }
        var text = json.ToJsonString();
        text = scenario switch
        {
            "duplicate" => "{\"weekly\":true," + text[1..],
            "oversize" => text + new string(' ', 4096),
            "truncated" => text[..^1],
            _ => text
        };
        string path = Path.Combine(_folder.FullName, "input.json");
        File.WriteAllText(path, text);
        var failure = Record.Exception(() => CheckReport.Read(path));
        Assert.True(failure is InvalidDataException or JsonException);
    }
}
