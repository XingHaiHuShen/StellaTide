using System.Diagnostics;
using System.Runtime.InteropServices;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Windows;
using StellaTide.Localization;

namespace StellaTide.Tests;

public sealed class WindowsDiagnosticsTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("StellaTide Diagnostics ");
    private string Executable => Path.Combine(_folder.FullName, WindowsUpdateFiles.Executable);

    private static void AssertBlockedByDiagnostics(string path)
    {
        var blocked = Assert.Throws<UpdateBlockedException>(() => WindowsUpdateGate.StartUpdate(path));
        Assert.Equal(UpdateBlocker.Diagnostics, blocked.Reason);
    }

    [Fact]
    public void OnlyTheExplicitDiagnosticCommandRunsTheWindow()
    {
        var calls = 0;
        int Run()
        {
            calls++;
            AssertBlockedByDiagnostics(Executable);
            Assert.Throws<IOException>(() => WindowsUpdateGate.JoinUpdate(Executable));
            return 7;
        }

        Assert.Null(WindowsDiagnostics.TryRun([], Executable, Run));
        Assert.Null(WindowsDiagnostics.TryRun(["--codex-activity-hook"], Executable, Run));
        Assert.Null(WindowsDiagnostics.TryRun([WindowsUpdateInstaller.HelperArgument], Executable, Run));
        Assert.Equal(-1, WindowsDiagnostics.TryRun(["--diagnose", "extra"], Executable, Run));
        Assert.Equal(-1, WindowsDiagnostics.TryRun(["--install-activity-hooks", "--diagnose"], Executable, Run));
        Assert.Equal(-1, WindowsDiagnostics.TryRun(["--diagnose=file"], Executable, Run));
        Assert.Equal(-1, WindowsDiagnostics.TryRun(["--DIAGNOSE"], Executable, Run));
        Assert.Equal(-1, WindowsDiagnostics.TryRun(["--diagnose"], null, Run));
        Assert.Equal(7, WindowsDiagnostics.TryRun(["--diagnose"], Executable, Run));
        Assert.Equal(1, calls);
        Assert.Empty(_folder.GetFileSystemInfos());
        using var update = WindowsUpdateGate.StartUpdate(Executable);
    }

    [Fact]
    public void DiagnosticsReleaseTheirOwnHandlesOnFailureAndRespectAnUpdate()
    {
        using (var first = WindowsUpdateGate.TryStartDiagnostic(Executable))
        {
            Assert.NotNull(first);
            Assert.Throws<InvalidOperationException>(() =>
                WindowsDiagnostics.TryRun(["--diagnose"], Executable, () => throw new InvalidOperationException()));
            AssertBlockedByDiagnostics(Executable.ToUpperInvariant());
        }
        using var update = WindowsUpdateGate.StartUpdate(Executable);
        Assert.Equal(-1, WindowsDiagnostics.TryRun(["--diagnose"], Executable, () => 0));
        using var anotherCopy = WindowsUpdateGate.TryStartDiagnostic(Path.Combine(_folder.FullName, "copy", "StellaTide.exe"));
        Assert.NotNull(anotherCopy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LastProcessExitReleasesTheGateEvenWithoutExplicitDisposal(bool update)
    {
        using var first = update ? WindowsUpdateGate.StartUpdate(Executable) : WindowsUpdateGate.TryStartDiagnostic(Executable);
        Assert.NotNull(first);
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            ArgumentList =
            {
                "-NoProfile", "-NonInteractive", "-Command",
                """
                $ErrorActionPreference = 'Stop'
                $handle = [Threading.EventWaitHandle]::OpenExisting($env:STELLATIDE_TEST_GATE)
                [Console]::WriteLine('ready')
                $null = [Console]::ReadLine()
                [GC]::KeepAlive($handle)
                """
            }
        };
        start.Environment["STELLATIDE_TEST_GATE"] = @"Global\" + WindowsUpdateGate.NameFor(Executable);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            Assert.Equal("ready", await process.StandardOutput.ReadLineAsync(timeout.Token));
            first.Dispose();
            if (update)
            {
                Assert.Null(WindowsUpdateGate.TryStartDiagnostic(Executable));
            }
            else
            {
                AssertBlockedByDiagnostics(Executable);
            }
        }
        finally
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
        }
        Assert.Equal(0, process.ExitCode);
        using var next = WindowsUpdateGate.StartUpdate(Executable);
    }

    [Fact]
    public void LaunchDoesNotInterpretTheExecutableAsShellInputOrReuseOtherArguments()
    {
        var command = WindowsDiagnostics.StartInfo(Executable);
        Assert.Equal(Executable, command.FileName);
        Assert.Equal(_folder.FullName, command.WorkingDirectory);
        Assert.False(command.UseShellExecute);
        Assert.Equal(["--diagnose"], command.ArgumentList);
        Assert.Throws<NotSupportedException>(() => WindowsDiagnostics.StartInfo("StellaTide.exe"));
        Assert.Throws<NotSupportedException>(() => WindowsDiagnostics.StartInfo(Path.Combine(_folder.FullName, "dotnet.exe")));
    }

    [Fact]
    public void UnsupportedHostUnavailableDesktopAndActiveUpdateReportFailure()
    {
        Assert.False(WindowsDiagnostics.TryLaunch(null));
        Assert.False(WindowsDiagnostics.TryCreateDesktopShortcut(_folder.FullName, "dotnet.exe"));
        Assert.False(WindowsDiagnostics.TryCreateDesktopShortcut(string.Empty, Executable));
        using var update = WindowsUpdateGate.StartUpdate(Executable);
        Assert.False(WindowsDiagnostics.TryLaunch(Executable));
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public void ShortcutUsesTheExactInstallationAndPreservesOtherDesktopFiles()
    {
        File.WriteAllText(Executable, "test executable");
        var name = Strings.Get("Diagnostics_Title");
        var existing = Path.Combine(_folder.FullName, name + ".lnk");
        File.WriteAllText(existing, "unrelated");
        Assert.True(WindowsDiagnostics.TryCreateDesktopShortcut(_folder.FullName, Executable));
        var created = Path.Combine(_folder.FullName, name + " (2).lnk");
        Assert.Equal("unrelated", File.ReadAllText(existing));
        Assert.Equal(3, _folder.GetFiles().Length);
        Assert.True(File.Exists(created));
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        try
        {
            dynamic shortcut = shell.CreateShortcut(created);
            try
            {
                Assert.Equal(Executable, (string)shortcut.TargetPath, ignoreCase: true);
                Assert.Equal(_folder.FullName, (string)shortcut.WorkingDirectory, ignoreCase: true);
                Assert.Equal("--diagnose", (string)shortcut.Arguments);
            }
            finally
            {
                Marshal.ReleaseComObject(shortcut);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(shell);
        }
    }

    public void Dispose() => _folder.Delete(recursive: true);
}
