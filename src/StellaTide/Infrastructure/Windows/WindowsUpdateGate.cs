using System.IO;
using System.Security.Cryptography;
using System.Text;
using StellaTide.Application.Updates;

namespace StellaTide.Infrastructure.Windows;

// A named event is created atomically and disappears when its last handle closes,
// even on process failure. Its initial state never changes: signaled for an
// update, unsignaled for one or more diagnostics. A mutex would be thread-owned
// and could not span both async preparation and the helper process.
internal static class WindowsUpdateGate
{
    private static readonly NamedWaitHandleOptions Options = new() { CurrentUserOnly = true, CurrentSessionOnly = false };

    internal static string NameFor(string executable)
    {
        var path = Path.GetFullPath(executable).ToUpperInvariant();
        return "StellaTide.Install." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
    }

    internal static IDisposable? TryStartDiagnostic(string executable)
    {
        var gate = new EventWaitHandle(false, EventResetMode.ManualReset, NameFor(executable), Options);
        if (!gate.WaitOne(0))
        {
            return gate;
        }
        gate.Dispose();
        return null;
    }

    internal static IDisposable StartUpdate(string executable)
    {
        var gate = new EventWaitHandle(true, EventResetMode.ManualReset, NameFor(executable), Options, out var created);
        if (created)
        {
            return gate;
        }
        using (gate)
        {
            if (!gate.WaitOne(0))
            {
                throw new UpdateBlockedException(UpdateBlocker.Diagnostics);
            }
            throw new InvalidOperationException("An update is already in progress.");
        }
    }

    internal static IDisposable JoinUpdate(string executable)
    {
        if (EventWaitHandle.TryOpenExisting(NameFor(executable), Options, out var gate))
        {
            if (gate.WaitOne(0))
            {
                return gate;
            }
            gate.Dispose();
        }
        throw new IOException("Missing update handoff.");
    }
}
