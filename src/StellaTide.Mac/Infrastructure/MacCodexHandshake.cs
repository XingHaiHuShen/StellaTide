using System.Text.Json;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Mac.Infrastructure;

// History and session queries request the experimental API. Quota and diagnostics
// use their own capability set. The caller owns the deadline and connection.
internal static class MacCodexHandshake
{
    internal static async Task InitializeAsync(JsonRpcConnection rpc, CancellationToken token)
    {
        var hello = await rpc.RequestAsync("initialize", new
        {
            clientInfo = new { name = "stellatide", title = "StellaTide", version = Program.VersionNumber.ToString() },
            capabilities = new { experimentalApi = true, optOutNotificationMethods = Array.Empty<string>() }
        }, token).ConfigureAwait(false);
        if (hello.ValueKind != JsonValueKind.Object) throw new JsonException();
        await rpc.NotifyAsync("initialized", new { }, token).ConfigureAwait(false);
    }
}
