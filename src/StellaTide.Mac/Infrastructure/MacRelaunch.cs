using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace StellaTide.Mac.Infrastructure;

internal sealed class MacRelaunchException(InstallIssue issue) : IOException("The update handoff failed.")
{
    internal InstallIssue Issue { get; } = issue;
}

// AppKit serializes these transitions. Once the candidate promises readiness,
// defer a normal quit until the installer accepts, rejects or disconnects.
// The client deadline still bounds the wait. Never start work for a quitting app.
internal sealed class MacRelaunchDecision
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _awaitingDecision;
    private bool _quitRequested;

    internal Task Ready => _ready.Task;

    internal void MarkReady()
    {
        _awaitingDecision = true;
        _ready.TrySetResult();
    }

    internal bool DeferQuit()
    {
        if (!_awaitingDecision) return false;
        _quitRequested = true;
        return true;
    }

    internal bool Finish()
    {
        _awaitingDecision = false;
        return _quitRequested;
    }
}

// The only launch argument is a one-use rendezvous ID. No invocation can
// nominate an app to replace, a backup folder or a command to run.
internal static class MacRelaunch
{
    private const string Prefix = "--stellatide-relaunch=";
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private const byte Accept = 1;
    private const byte CheckReady = 2;
    private const byte Ready = 3;
    private const byte AcceptWithGrantWarning = 4;

    internal static Guid? Parse(string[] arguments)
    {
        Guid? result = null;
        foreach (var argument in arguments)
        {
            if (!argument.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            if (result != null || !Guid.TryParseExact(argument.AsSpan(Prefix.Length), "N", out var id) || id == Guid.Empty)
                throw new InvalidDataException("Invalid update rendezvous.");
            result = id;
        }
        return result;
    }

    // LaunchServices and a shell can have different TMPDIRs. A short, unique
    // absolute socket name also fits Darwin's Unix-domain path limit.
    internal static string PipeName(Guid id) => (OperatingSystem.IsMacOS() ? "/private/tmp/" : "") + $"stellatide-{id:N}";

    private static byte[] Identity(string executable, Version version) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"StellaTide/1\n{version}\n{executable.Normalize()}"));

    internal static Task OpenAsync(string app, Version version, Action verifyInstallation, CancellationToken cancellationToken,
        Func<bool>? transfer = null) =>
        WaitForStartAsync(app, version, OpenInstanceAsync, verifyInstallation, cancellationToken, transfer: transfer);

    internal static async Task WaitForStartAsync(string app, Version version,
        Func<string, string, CancellationToken, Task> launch, Action verifyInstallation, CancellationToken cancellationToken,
        TimeSpan? waitBudget = null, Func<bool>? transfer = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(waitBudget ?? TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        var id = Guid.NewGuid();
        var issue = InstallIssue.Connection;
        try
        {
            using var server = new NamedPipeServerStream(PipeName(id), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, Options);
            token.ThrowIfCancellationRequested();
            issue = InstallIssue.Launch;
            await launch(app, $"{Prefix}{id:N}", token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            issue = InstallIssue.Connection;
            await server.WaitForConnectionAsync(token).ConfigureAwait(false);
            var expected = Identity(Path.Combine(app, "Contents", "MacOS", "StellaTide"), version);
            var actual = new byte[expected.Length];
            await server.ReadExactlyAsync(actual, token).ConfigureAwait(false);

            // A missing or incomplete reply proves nothing about the launched path.
            // The app must match and both bundles must still be in place.
            issue = InstallIssue.Identity;
            if (!actual.AsSpan().SequenceEqual(expected))
                throw new IOException("Unexpected app or version after relaunch.");
            token.ThrowIfCancellationRequested();
            verifyInstallation();
            issue = InstallIssue.Connection;
            token.ThrowIfCancellationRequested();
            // A candidate may have begun closing while the installed bundles
            // were being checked. Require another pass through its AppKit loop
            // before releasing any grants or retiring the original.
            await server.WriteAsync(new byte[] { CheckReady }, token).ConfigureAwait(false);
            var reply = new byte[1];
            await server.ReadExactlyAsync(reply, token).ConfigureAwait(false);
            if (reply[0] != Ready) throw new IOException("The new app is not ready.");
            token.ThrowIfCancellationRequested();
            issue = InstallIssue.Identity;
            bool warn = transfer?.Invoke() == true;
            issue = InstallIssue.Connection;
            // The last byte commits the handoff. A late candidate that never gets
            // permission to take over must close instead of running beside the old app.
            await server.WriteAsync(new byte[] { warn ? AcceptWithGrantWarning : Accept }, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not InvalidDataException && !cancellationToken.IsCancellationRequested)
        {
            // Keep the phase, never the opener's output, paths or socket name.
            throw new MacRelaunchException(issue == InstallIssue.Launch && token.IsCancellationRequested
                ? InstallIssue.LaunchTimeout : issue);
        }
    }

    internal static async Task<bool> ConfirmAsync(Guid id, string executable, Version version, CancellationToken cancellationToken,
        Func<CancellationToken, Task>? checkReady = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var client = new NamedPipeClientStream(".", PipeName(id), PipeDirection.InOut, Options);
        await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
        await client.WriteAsync(Identity(executable, version), timeout.Token).ConfigureAwait(false);
        var accepted = new byte[1];
        await client.ReadExactlyAsync(accepted, timeout.Token).ConfigureAwait(false);
        // A released installer sends Accept directly. Only a newer installer
        // can delegate a failed automatic-reset preference warning to us.
        if (accepted[0] == CheckReady)
        {
            if (checkReady != null) await checkReady(timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            await client.WriteAsync(new byte[] { Ready }, timeout.Token).ConfigureAwait(false);
            await client.ReadExactlyAsync(accepted, timeout.Token).ConfigureAwait(false);
            if (accepted[0] == AcceptWithGrantWarning) return true;
        }
        if (accepted[0] != Accept) throw new IOException("The update was not accepted.");
        return false;
    }

    private static async Task OpenInstanceAsync(string app, string argument, CancellationToken cancellationToken)
    {
        // Ask LaunchServices to apply normal macOS policy to the quarantined
        // bundle. Without -n, open can simply reactivate this running process.
        var start = new ProcessStartInfo("/usr/bin/open")
        {
            UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true,
            ArgumentList = { "-n", app, "--args", argument }
        };
        using var opener = Process.Start(start) ?? throw new IOException("Could not request a relaunch.");
        try
        {
            opener.BeginOutputReadLine();
            opener.BeginErrorReadLine();
            await opener.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (opener.ExitCode != 0) throw new IOException("macOS declined the relaunch.");
        }
        catch (OperationCanceledException)
        {
            if (!opener.HasExited) opener.Kill();
            throw;
        }
    }
}
