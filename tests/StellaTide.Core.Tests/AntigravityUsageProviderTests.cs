using System.Diagnostics;
using System.Security;
using System.Text;
using StellaTide.Application;
using StellaTide.Infrastructure.Antigravity;

namespace StellaTide.Core.Tests;

public sealed class AntigravityUsageProviderTests
{
    private const string Marker = "synthetic-private-value";
    private static readonly string Selected = Path.Combine(Path.GetTempPath(), "test tools", Marker);
    private const string Usage = """
        {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[
          {"name":"Gemini Models","buckets":[{"id":"gemini-5h","window":"5h","remaining_fraction":0.5}]}
        ]}}}
        """;

    private static Task<(int, byte[], byte[])> Reply(int code = 0, string output = Usage, string error = Marker) =>
        Task.FromResult((code, Encoding.UTF8.GetBytes(output), Encoding.UTF8.GetBytes(error)));

    [Fact]
    public async Task RevalidatesEveryLaunchButOnlyChecksLoginOnFirstConnectionOrToolChange()
    {
        var tool = Selected;
        var commands = new List<ProcessStartInfo>();
        var paths = new List<string?>();
        var leases = new List<MemoryStream>();
        int checks = 0;
        var provider = new AntigravityUsageProvider((path, _) =>
        {
            paths.Add(path);
            var lease = new MemoryStream();
            leases.Add(lease);
            return new(tool, lease, () => checks++);
        }, Selected)
        {
            Run = (start, _) =>
            {
                commands.Add(start);
                Assert.True(leases[^1].CanRead);
                Assert.Equal(commands.Count, checks);
                Assert.True(Directory.Exists(start.WorkingDirectory));
                Assert.Empty(Directory.EnumerateFileSystemEntries(start.WorkingDirectory));
                return Reply(output: start.ArgumentList[0] == "login" ? Marker : Usage);
            }
        };
        Assert.Empty(paths);
        var first = await provider.ReadAsync(default);
        Assert.Equal(0.5, Assert.Single(first.Gemini).RemainingFraction);
        await provider.ReadAsync(default);
        tool += "-replacement";
        await provider.ReadAsync(default);

        Assert.Equal(["login --status", "usage --json", "usage --json", "login --status", "usage --json"],
            commands.Select(start => string.Join(' ', start.ArgumentList)));
        Assert.Equal([Selected, Selected, Selected, tool, tool], commands.Select(start => start.FileName));
        Assert.Equal([Selected, Selected, Selected], paths);
        Assert.All(leases, lease => Assert.False(lease.CanRead));
        Assert.All(commands, start =>
        {
            Assert.False(start.UseShellExecute);
            Assert.True(start.CreateNoWindow && start.RedirectStandardInput &&
                        start.RedirectStandardOutput && start.RedirectStandardError);
            Assert.Empty(start.StandardInputEncoding!.GetPreamble());
            Assert.Equal("true", start.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"]);
            Assert.DoesNotContain("CODEX_HOME", start.Environment.Keys);
            Assert.DoesNotContain("OPENAI_API_KEY", start.Environment.Keys);
            Assert.DoesNotContain("GOOGLE_API_KEY", start.Environment.Keys);
            Assert.DoesNotContain("DYLD_INSERT_LIBRARIES", start.Environment.Keys);
            Assert.NotEqual(Environment.CurrentDirectory, start.WorkingDirectory);
            Assert.False(Directory.Exists(start.WorkingDirectory));
        });
    }

    [Fact]
    public async Task UntrustedOrMissingToolNeverStartsAndErrorsCannotExposeThePath()
    {
        foreach (var reason in new[] { "missing", "unverified", "relative", "swapped" })
        {
            int launches = 0;
            int checks = 0;
            using var lease = new MemoryStream();
            var provider = new AntigravityUsageProvider((_, _) => reason switch
            {
                "missing" => throw new FileNotFoundException(Marker),
                "unverified" => throw new SecurityException(Marker),
                "relative" => new(Marker, lease),
                _ => new(Selected, lease, () => { if (++checks == 2) throw new SecurityException(Marker); })
            }, null)
            {
                Run = (_, _) => { launches++; return Reply(); }
            };
            var error = await FailureAsync(provider);
            Assert.Equal(reason == "missing" ? AntigravityError.NotFound : AntigravityError.Untrusted, error);
            Assert.Equal(reason == "swapped" ? 1 : 0, launches);
            if (reason is "swapped" or "relative") Assert.False(lease.CanRead);
        }
    }

    [Fact]
    public async Task LosingTrustRequiresANewLoginCheckEvenAtTheSamePath()
    {
        var commands = new List<string>();
        bool trusted = true;
        var provider = new AntigravityUsageProvider((_, _) =>
            trusted ? new(Selected) : throw new SecurityException(Marker), null)
        {
            Run = (start, _) => { commands.Add(start.ArgumentList[0]); return Reply(); }
        };
        await provider.ReadAsync(default);
        trusted = false;
        Assert.Equal(AntigravityError.Untrusted, await FailureAsync(provider));
        trusted = true;
        await provider.ReadAsync(default);
        Assert.Equal(["login", "usage", "login", "usage"], commands);
    }

    [Fact]
    public async Task AFailedUsageRechecksLoginAndASignedOutAccountMustReconnect()
    {
        var commands = new List<string>();
        int[] codes = [1, 0, 1, 1, 0, 0];
        var provider = new AntigravityUsageProvider((_, _) => new(Selected), null)
        {
            Run = (start, _) =>
            {
                commands.Add(start.ArgumentList[0]);
                return Reply(codes[commands.Count - 1]);
            }
        };
        Assert.Equal(AntigravityError.SignedOut, await FailureAsync(provider));
        Assert.Equal(AntigravityError.SignedOut, await FailureAsync(provider));
        Assert.True((await provider.ReadAsync(default)).HasBuckets);
        Assert.Equal(["login", "login", "usage", "login", "login", "usage"], commands);
    }

    [Fact]
    public async Task AnUnsupportedLoginFlagCannotBeMistakenForASignedOutAccount()
    {
        var provider = new AntigravityUsageProvider((_, _) => new(Selected), null)
        {
            Run = (_, _) => Reply(1, Marker, "unknown flag: --status")
        };
        Assert.Equal(AntigravityError.Unsupported, await FailureAsync(provider));
    }

    [Theory]
    [InlineData(0, """{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[]}}}""", "Unavailable")]
    [InlineData(0, "{", "Unsupported")]
    [InlineData(0, """{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"name":"Gemini Models","buckets":[{"id":"gemini-5h","window":"5h","remaining_fraction":"0.8"}]}]}}}""", "Unsupported")]
    [InlineData(0, """{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"name":"Renamed","buckets":[{"id":"a","window":"5h","remaining_fraction":0.8}]}]}}}""", "Unsupported")]
    [InlineData(1, "HTTP 429 Too Many Requests", "RateLimited")]
    [InlineData(1, "unknown command usage", "Unsupported")]
    [InlineData(1, "context deadline exceeded", "Timeout")]
    [InlineData(1, "network error at host:4290", "Failed")]
    [InlineData(1, "HTTP 4290", "Failed")]
    public async Task DistinguishesNoQuotaFromAnInvalidOrFailedCommand(int code, string response, string expected)
    {
        var provider = new AntigravityUsageProvider((_, _) => new(Selected), null)
        {
            Run = (start, _) => start.ArgumentList[0] == "login" ? Reply(output: Marker)
                : code == 0 ? Reply(output: response) : Reply(code, Marker, response + Marker)
        };
        Assert.Equal(expected, (await FailureAsync(provider)).ToString());
    }

    [Fact]
    public async Task CancelledUsageDiscardsALateReadingAndReleasesTheLease()
    {
        using var lease = new MemoryStream();
        using var stop = new CancellationTokenSource();
        var provider = new AntigravityUsageProvider((_, _) => new(Selected, lease), null)
        {
            Run = (start, _) =>
            {
                if (start.ArgumentList[0] == "usage") stop.Cancel();
                return Reply();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.ReadAsync(stop.Token));
        Assert.False(lease.CanRead);
    }

    [Fact]
    public async Task DeadlineAndCallerCancellationAreDistinct()
    {
        int launches = 0;
        var provider = new AntigravityUsageProvider((_, _) => new(Selected), null)
        {
            ReadTimeout = TimeSpan.FromMilliseconds(100),
            Run = async (_, token) =>
            {
                launches++;
                await Task.Delay(Timeout.Infinite, token);
                return default;
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.ReadAsync(new CancellationToken(canceled: true)));
        Assert.Equal(0, launches);
        Assert.Equal(AntigravityError.Timeout, await FailureAsync(provider));
    }

    private static async Task<AntigravityError> FailureAsync(AntigravityUsageProvider provider)
    {
        var failure = await Assert.ThrowsAsync<AntigravityException>(() => provider.ReadAsync(default));
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain(Marker, failure.ToString(), StringComparison.Ordinal);
        return failure.Error;
    }

    [Fact]
    public async Task ReadsBothPipesWithoutNewlinesAndClosesStandardInput()
    {
        var start = SyntheticProcess(
            "if ([Console]::In.Read() -ne -1) { exit 9 }; [Console]::Error.Write('x' * 61440); [Console]::Write('y' * 196608)",
            "if read -r line; then exit 9; fi; head -c 61440 /dev/zero >&2; head -c 196608 /dev/zero");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await AntigravityProcess.RunAsync(start, timeout.Token);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(61440, result.Error.Length);
        Assert.Equal(196608, result.Output.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OversizedOutputStopsTheWriterBeforeItsDeadline(bool stderr)
    {
        var start = SyntheticProcess(
            $"[Console]::{(stderr ? "Error" : "Out")}.Write('x' * 2097152); [Threading.Thread]::Sleep(30000)",
            $"head -c 2097152 /dev/zero {(stderr ? ">&2" : "")}; exec sleep 30");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var failure = await Assert.ThrowsAsync<AntigravityException>(
            () => AntigravityProcess.RunAsync(start, timeout.Token));
        Assert.Equal(AntigravityError.Unsupported, failure.Error);
        Assert.False(timeout.IsCancellationRequested);
    }

    [Fact]
    public async Task CancellationWaitsForOurProcessToExit()
    {
        var start = SyntheticProcess(
            "[IO.File]::WriteAllText('pid', $PID.ToString()); [IO.File]::Move('pid','ready'); [Threading.Thread]::Sleep(30000)",
            "echo $$ > pid; mv pid ready; exec sleep 30");
        var directory = Directory.CreateTempSubdirectory("StellaTide-test-agy-");
        start.WorkingDirectory = directory.FullName;
        var path = Path.Combine(directory.FullName, "ready");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = AntigravityProcess.RunAsync(start, timeout.Token);
        try
        {
            while (!File.Exists(path))
            {
                Assert.False(pending.IsCompleted);
                await Task.Delay(10, timeout.Token);
            }
            Assert.True(int.TryParse(await File.ReadAllTextAsync(path, timeout.Token), out int id));
            using var child = Process.GetProcessById(id);
            await timeout.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.True(child.HasExited);
        }
        finally
        {
            await timeout.CancelAsync();
            await Record.ExceptionAsync(() => pending);
            File.Delete(Path.Combine(directory.FullName, "pid"));
            File.Delete(path);
            directory.Delete();
        }
    }

    // Fixed system executables produce synthetic bytes only. Neither the CLI
    // nor any credentials are needed on either desktop.
    private static ProcessStartInfo SyntheticProcess(string windows, string unix)
    {
        bool win = OperatingSystem.IsWindows();
        string path = win ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
            : "/bin/sh";
        var info = AntigravityProcess.StartInfo(path, Path.GetTempPath(), status: false);
        info.ArgumentList.Clear();
        if (win)
        {
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-NonInteractive");
            info.ArgumentList.Add("-Command");
            info.ArgumentList.Add(windows);
        }
        else
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(unix);
        }
        return info;
    }
}
