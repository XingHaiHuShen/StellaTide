using System.Text;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Logging;

namespace StellaTide.Tests;

public sealed class DiagnosticPrivacyTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("StellaTide.Tests.Diagnostics.");

    public void Dispose() => _directory.Delete(recursive: true);

    [Fact]
    public async Task NoisyServerStillInitializesAndLogsEachStreamOnceWithoutItsContents()
    {
        var script = Path.Combine(_directory.FullName, "noisy.cmd");
        await File.WriteAllTextAsync(script, """
            @echo off
            set /p request=
            echo private-stdout
            echo private-stdout-again
            for /l %%i in (1,1,1024) do >&2 echo private-stderr
            echo {"id":1,"result":{}}
            set /p notification=
            set /p next=
            """, Encoding.ASCII);

        var logger = new FileLogger(_directory.FullName);
        var stderr = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var session = new CodexAppServerSession();
        await using var usage = new CodexUsageProvider(session);
        void OnDiagnostic(object? sender, string message)
        {
            logger.Info(message);
            if (message.Contains("stderr", StringComparison.Ordinal))
            {
                stderr.TrySetResult();
            }
        }
        usage.DiagnosticMessage += OnDiagnostic;
        await using (await session.StartConnectionAsync(CodexProcessStartInfoFactory.Create(script), null, timeout.Token))
        {
            await stderr.Task.WaitAsync(timeout.Token);
            usage.DiagnosticMessage -= OnDiagnostic;
        }

        var lines = ReadLog();
        Assert.DoesNotContain(lines, line => line.Contains("private-", StringComparison.Ordinal));
        Assert.Single(lines, line => line.Contains("stderr", StringComparison.Ordinal));
        Assert.Single(lines, line => line.Contains("stdout", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReaderAndGlobalErrorsRetainStageAndExceptionTypeOnly()
    {
        var script = Path.Combine(_directory.FullName, "notify.cmd");
        await File.WriteAllTextAsync(script, """
            @echo off
            set /p request=
            echo {"method":"private-notification"}
            set /p next=
            """, Encoding.ASCII);

        var logger = new FileLogger(_directory.FullName);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var session = new CodexAppServerSession();
        session.DiagnosticMessage += (_, message) => logger.Info(message);
        session.NotificationReceived += (_, method) => throw new IOException(method);
        var error = await Assert.ThrowsAsync<IOException>(() =>
            session.StartConnectionAsync(CodexProcessStartInfoFactory.Create(script), null, timeout.Token));
        Assert.Equal("private-notification", error.Message);
        logger.LogError("Background task failed.", new AggregateException("private-outer", error));

        var lines = ReadLog();
        Assert.DoesNotContain(lines, line => line.Contains("private-", StringComparison.Ordinal));
        Assert.All(lines, line => Assert.DoesNotContain(nameof(DiagnosticPrivacyTests), line, StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("stdout", StringComparison.Ordinal) &&
            line.Contains(nameof(IOException), StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("Background task failed.", StringComparison.Ordinal) &&
            line.Contains(nameof(IOException), StringComparison.Ordinal));
    }

    private string[] ReadLog() =>
        _directory.EnumerateFiles("stellatide-*.log").SelectMany(file => File.ReadAllLines(file.FullName)).ToArray();
}
