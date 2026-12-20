using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace StellaTide.Mac.Infrastructure;

// The only launch argument is a one-use rendezvous ID. No invocation can
// nominate an app to replace, a backup folder or a command to run.
internal static class MacRelaunch
{
    private const string Prefix = "--stellatide-relaunch=";
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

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

    internal static Task OpenAsync(string app, Version version, Action verifyInstallation, CancellationToken cancellationToken) =>
        WaitForStartAsync(app, version, OpenInstanceAsync, verifyInstallation, cancellationToken);

    internal static async Task WaitForStartAsync(string app, Version version,
        Func<string, string, CancellationToken, Task> launch, Action verifyInstallation, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        var id = Guid.NewGuid();
        using var server = new NamedPipeServerStream(PipeName(id), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, Options);
        token.ThrowIfCancellationRequested();
        await launch(app, $"{Prefix}{id:N}", token).ConfigureAwait(false);
        await server.WaitForConnectionAsync(token).ConfigureAwait(false);
        var expected = Identity(Path.Combine(app, "Contents", "MacOS", "StellaTide"), version);
        var actual = new byte[expected.Length];
        await server.ReadExactlyAsync(actual, token).ConfigureAwait(false);
        if (!actual.AsSpan().SequenceEqual(expected))
            throw new IOException("Unexpected app or version after relaunch.");

        // The user may have moved either bundle while a system prompt was open.
        verifyInstallation();
        token.ThrowIfCancellationRequested();
        // The last byte commits the handoff. A late candidate that never gets
        // permission to take over must close instead of running beside the old app.
        await server.WriteAsync(new byte[] { 1 }, token).ConfigureAwait(false);
    }

    internal static async Task ConfirmAsync(Guid id, string executable, Version version, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var client = new NamedPipeClientStream(".", PipeName(id), PipeDirection.InOut, Options);
        await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
        await client.WriteAsync(Identity(executable, version), timeout.Token).ConfigureAwait(false);
        var accepted = new byte[1];
        await client.ReadExactlyAsync(accepted, timeout.Token).ConfigureAwait(false);
        if (accepted[0] != 1) throw new IOException("The update was not accepted.");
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
