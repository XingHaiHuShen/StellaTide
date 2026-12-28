using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using StellaTide.Application;

namespace StellaTide.Infrastructure.Antigravity;

internal static class AntigravityProcess
{
    private const int OutputLimit = 1024 * 1024;
    private const int ErrorLimit = 64 * 1024;

    // Keep the CLI's own user profile and network settings. Do not forward
    // API keys, other clients' configuration or loader overrides.
    private static readonly string[] InheritedVariables =
    [
        "HOME", "USERPROFILE", "LOCALAPPDATA", "APPDATA", "ProgramData", "SystemRoot", "WINDIR",
        "TEMP", "TMP", "TMPDIR", "LANG", "LC_ALL", "LC_CTYPE", "XDG_CONFIG_HOME", "XDG_DATA_HOME",
        "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "NO_PROXY", "https_proxy", "http_proxy", "all_proxy", "no_proxy"
    ];

    internal static ProcessStartInfo StartInfo(string path, string directory, bool status)
    {
        var start = new ProcessStartInfo(path)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            ArgumentList = { status ? "login" : "usage", status ? "--status" : "--json" }
        };
        start.Environment.Clear();
        foreach (string name in InheritedVariables)
        {
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        }
        start.Environment["PATH"] = OperatingSystem.IsWindows() ? Environment.SystemDirectory : "/usr/bin:/bin:/usr/sbin:/sbin";
        start.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        return start;
    }

    internal static async Task<(int ExitCode, byte[] Output, byte[] Error)> RunAsync(
        ProcessStartInfo start, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        Task? completion = null;
        try
        {
            process.StandardInput.Close();
            var output = ReadAsync(process.StandardOutput.BaseStream, OutputLimit, stop);
            var error = ReadAsync(process.StandardError.BaseStream, ErrorLimit, stop);
            completion = Task.WhenAll(output, error, process.WaitForExitAsync(CancellationToken.None));
            // A full pipe can keep a writer alive indefinitely. Stop waiting
            // as soon as either stream exceeds its limit, then reap our child.
            await completion.WaitAsync(stop.Token).ConfigureAwait(false);
            stop.Token.ThrowIfCancellationRequested();
            return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new AntigravityException(AntigravityError.Unsupported);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
                {
                    if (!process.HasExited) process.Kill();
                }
            }
            if (completion is not null)
            {
                await completion.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private static async Task<byte[]> ReadAsync(Stream stream, int limit, CancellationTokenSource stop)
    {
        using var data = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            int count = await stream.ReadAsync(chunk, stop.Token).ConfigureAwait(false);
            if (count == 0) return data.ToArray();
            if (data.Length + count > limit)
            {
                await stop.CancelAsync().ConfigureAwait(false);
                return [];
            }
            data.Write(chunk, 0, count);
        }
    }
}
