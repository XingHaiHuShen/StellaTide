using System.ComponentModel;
using System.Text;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Tests;

public sealed class CodexAppServerStartupTests
{
    [Theory]
    [InlineData("codex.cmd", true)]
    [InlineData("codex.bat", true)]
    [InlineData("codex.exe", false)]
    public void ExplicitCommandsKeepTheirOwnLauncherAndTransport(string name, bool script)
    {
        var command = Path.Combine(Path.GetTempPath(), "custom path", name);
        var (info, fallback) = CodexProcessStartInfoFactory.Resolve(command, autoDetected: false);

        Assert.Null(fallback);
        Assert.Equal(script ? Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe" : command, info.FileName);
        string[] arguments = script ? ["/d", "/c", "call", command, "app-server"] : ["app-server"];
        Assert.Equal(arguments, info.ArgumentList);
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.True(info.RedirectStandardInput && info.RedirectStandardOutput && info.RedirectStandardError);
        Assert.Empty(info.StandardInputEncoding!.GetPreamble());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaunchOrHandshakeFailureFallsBackToTheOriginalCommandOnce(bool failsDuringHandshake)
    {
        var temp = Directory.CreateTempSubdirectory("StellaTide.Cli Test.");
        try
        {
            var script = Path.Combine(temp.FullName, "codex.cmd");
            // cmd's "set /p" can consume both the initialized notification and the
            // next request in one pipe read. Use one buffered reader for the session.
            // cmd drops inherited PATH values longer than 8191 characters.
            await File.WriteAllTextAsync(script, """
                @echo off
                if not "%~1"=="app-server" exit /b 1
                "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -Command "while ($null -ne ($line = [Console]::ReadLine())) { $r = ConvertFrom-Json -InputObject $line; if ($null -ne $r.id) { [Console]::WriteLine((ConvertTo-Json -Compress -InputObject @{id=$r.id;result=@{ok=$true}})) } }"
                """, Encoding.ASCII);
            var first = Path.Combine(temp.FullName, failsDuringHandshake ? "bad-init.cmd" : "missing.exe");
            if (failsDuringHandshake)
            {
                await File.WriteAllTextAsync(first, """
                    @echo off
                    set /p req=
                    echo {"id":1,"error":{"code":-1,"message":"initialization failed"}}
                    set /p req=
                    """, Encoding.ASCII);
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var session = new CodexAppServerSession();
            await using var connection = await session.StartConnectionAsync(
                CodexProcessStartInfoFactory.Create(first), script, timeout.Token);
            var result = await connection.RequestAsync("test", null, timeout.Token);
            Assert.True(result.GetProperty("ok").GetBoolean());
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task BlockedDiscoveryCanBeCancelledAndSharedOnlyWhilePending()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var missing = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var calls = 0;
        await using var session = new CodexAppServerSession(() =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            release.Wait(timeout.Token);
            return (CodexProcessStartInfoFactory.Create(missing), null);
        });

        Task retry;
        try
        {
            var first = session.RequestAsync("test", null, cancel.Token);
            await started.Task.WaitAsync(timeout.Token);
            await cancel.CancelAsync();
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(timeout.Token));
            Assert.Equal(cancel.Token, cancelled.CancellationToken);
            retry = session.RequestAsync("test", null, timeout.Token);
        }
        finally
        {
            release.Set();
        }

        await Assert.ThrowsAsync<Win32Exception>(() => retry);
        Assert.Equal(1, calls);
        await Assert.ThrowsAsync<Win32Exception>(() => session.RequestAsync("test", null, timeout.Token));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task DoesNotRetryCancellationOrRepeatAFailedFallback()
    {
        var missing = CodexProcessStartInfoFactory.Create(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
        await using var session = new CodexAppServerSession();
        var messages = new List<string>();
        session.DiagnosticMessage += (_, message) => messages.Add(message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.StartConnectionAsync(missing, missing.FileName, new CancellationToken(canceled: true)));
        Assert.Empty(messages);
        await Assert.ThrowsAsync<Win32Exception>(() =>
            session.StartConnectionAsync(missing, missing.FileName, CancellationToken.None));
        Assert.Single(messages);
    }
}
