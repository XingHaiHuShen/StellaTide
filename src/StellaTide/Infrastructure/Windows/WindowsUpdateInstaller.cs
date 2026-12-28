using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using StellaTide.Application.Updates;

namespace StellaTide.Infrastructure.Windows;

internal sealed class WindowsUpdateInstaller : IUpdateInstaller
{
    internal const string HelperArgument = "--apply-stellatide-update";
    private const string StartupVariable = "STELLATIDE_UPDATE_STARTED";
    private const string RollbackVariable = "STELLATIDE_UPDATE_ROLLED_BACK";
    private const string StartupEventPrefix = @"Local\StellaTide.Started.";
    private static readonly TimeSpan HandoffTimeout = TimeSpan.FromMinutes(1);

    public bool IsSupported => IsPortableBuild();

    [UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "Both the app and runtime assemblies must be bundled for an in-place update.")]
    private static bool IsPortableBuild() =>
#if DEBUG || ACTIVITY_PREVIEW || USAGE_PREVIEW
        false;
#else
        OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
        typeof(WindowsUpdateInstaller).Assembly.Location.Length == 0 && typeof(object).Assembly.Location.Length == 0 &&
        string.Equals(Path.GetFileName(Environment.ProcessPath), WindowsUpdateFiles.Executable, StringComparison.OrdinalIgnoreCase) &&
        !Environment.ProcessPath!.StartsWith(@"\\", StringComparison.Ordinal);
#endif

    public Task StartAsync(string archivePath, UpdateRelease release, CancellationToken cancellationToken) =>
        Task.Run(() => PrepareAsync(archivePath, release, cancellationToken), cancellationToken);

    private static async Task PrepareAsync(string archivePath, UpdateRelease release, CancellationToken cancellationToken)
    {
        if (!IsPortableBuild())
        {
            throw new NotSupportedException("In-place updates require the portable Windows x64 build.");
        }

        using var update = WindowsUpdateGate.StartUpdate(Environment.ProcessPath!);
        var files = WindowsUpdateFiles.Create(Environment.ProcessPath!);
        try
        {
            var current = typeof(WindowsUpdateInstaller).Assembly.GetName().Version!;
            var hashes = WindowsUpdatePackage.Extract(archivePath, release, current, files.Incoming, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            using var helperImage = files.CopyHelper();
            await HandOffAsync(files, hashes, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            files.DiscardPreparedFiles();
            throw;
        }
    }

    // The helper accepts no paths or commands. Only this instance of the installed executable
    // can authorize the copy it just started, over a private, same-user Windows pipe.
    private static async Task HandOffAsync(WindowsUpdateFiles files, byte[] hashes, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HandoffTimeout);
        using var server = new NamedPipeServerStream(files.PipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        cancellationToken.ThrowIfCancellationRequested();
        using var helper = Process.Start(new ProcessStartInfo(files.Helper)
        {
            ArgumentList = { HelperArgument },
            WorkingDirectory = files.Backup,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        }) ?? throw new IOException("Update assistant failed to start.");
        var committed = false;
        try
        {
            await server.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out var pid) || pid != helper.Id)
            {
                throw new IOException("Unexpected update assistant.");
            }
            await server.WriteAsync(hashes, timeout.Token).ConfigureAwait(false);
            var ready = new byte[1];
            await server.ReadExactlyAsync(ready, timeout.Token).ConfigureAwait(false);
            if (ready[0] != 1)
            {
                throw new IOException("Update assistant was not ready.");
            }
            // Extraction and verification take time. A new reader may have opened
            // an installed file since the initial check. We can still abort here.
            files.CheckTargetsAvailable();
            cancellationToken.ThrowIfCancellationRequested();
            // Commit point. The assistant still waits for a normal exit before changing any files.
            server.WriteByte(1);
            committed = true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Update handoff timed out.");
        }
        finally
        {
            if (!committed)
            {
                server.Dispose();
                helper.WaitForExit(TimeSpan.FromSeconds(2));
            }
        }
    }

    internal static int RunHelper()
    {
        if (!IsPortableBuild())
        {
            return -1;
        }
        try
        {
            var files = WindowsUpdateFiles.FromHelper(Environment.ProcessPath!);
            // Join before acknowledging the parent. Keep diagnostics out through
            // replacement, startup verification and any rollback after it exits.
            using var update = WindowsUpdateGate.JoinUpdate(files.Target);
            var hashes = new byte[WindowsUpdateFiles.HashBytes];
            using var parent = AcceptAsync(files, hashes).GetAwaiter().GetResult();
            if (!parent.WaitForExit(TimeSpan.FromMinutes(1)))
            {
                files.DiscardIncoming();
                return -1;
            }
            if (files.Apply(hashes, StartReplacement))
            {
                return 0;
            }
            using var originalImage = File.OpenRead(files.Target);
            files.VerifyOriginal();
            var restart = StartInfo(files.Target);
            restart.Environment[RollbackVariable] = "1";
            using var original = Process.Start(restart);
            return -1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or ArgumentException or OperationCanceledException or Win32Exception)
        {
            return -1;
        }
    }

    private static async Task<Process> AcceptAsync(WindowsUpdateFiles files, byte[] hashes)
    {
        using var timeout = new CancellationTokenSource(HandoffTimeout);
        using var client = new NamedPipeClientStream(".", files.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
        if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out var pid))
        {
            throw new IOException("Unknown update parent.");
        }
        var parent = Process.GetProcessById(pid);
        try
        {
            if (!string.Equals(parent.MainModule?.FileName, files.Target, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("Unexpected update parent.");
            }
            await client.ReadExactlyAsync(hashes, timeout.Token).ConfigureAwait(false);
            files.VerifyPrepared(hashes);
            client.WriteByte(1);
            var commit = new byte[1];
            await client.ReadExactlyAsync(commit, timeout.Token).ConfigureAwait(false);
            if (commit[0] != 1)
            {
                throw new IOException("Update cancelled.");
            }
            return parent;
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    private static ProcessStartInfo StartInfo(string path) => new(path)
    {
        WorkingDirectory = Path.GetDirectoryName(path)!,
        UseShellExecute = false
    };

    private static bool StartReplacement(string target)
    {
        var id = Guid.NewGuid().ToString("N");
        using var started = new EventWaitHandle(false, EventResetMode.ManualReset, StartupEventPrefix + id);
        var start = StartInfo(target);
        start.Environment[StartupVariable] = id;
        using var process = Process.Start(start);
        if (process is null)
        {
            return false;
        }
        var clock = Stopwatch.StartNew();
        while (!started.WaitOne(100))
        {
            if (process.HasExited)
            {
                return started.WaitOne(0);
            }
            if (clock.Elapsed >= TimeSpan.FromMinutes(1))
            {
                // Only the replacement we launched can be stopped, never the original instance.
                process.Kill();
                process.WaitForExit(TimeSpan.FromSeconds(10));
                return false;
            }
        }
        return true;
    }

    // Retain the same handoff for migration and readiness. Do not pass the
    // helper's environment variable on to any client started by this host.
    internal static EventWaitHandle? TakeStartupSignal()
    {
        var id = Environment.GetEnvironmentVariable(StartupVariable);
        if (id is null) return null;
        Environment.SetEnvironmentVariable(StartupVariable, null);
        return IsPortableBuild() && Guid.TryParseExact(id, "N", out _) &&
            EventWaitHandle.TryOpenExisting(StartupEventPrefix + id, out var started) ? started : null;
    }

    internal static bool ConsumeRollbackNotice()
    {
        var restored = Environment.GetEnvironmentVariable(RollbackVariable) == "1";
        if (restored)
        {
            Environment.SetEnvironmentVariable(RollbackVariable, null);
        }
        return restored;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int clientProcessId);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int serverProcessId);
}
