using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using StellaTide.MacCheck.Tests;

namespace StellaTide.Mac.Tests;

internal static class TokenCli
{
    internal static int Run(string mode)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var hello = Read();
        var options = hello.GetProperty("params");
        var client = options.GetProperty("clientInfo");
        var capabilities = options.GetProperty("capabilities");
        if (hello.GetProperty("method").GetString() != "initialize" ||
            client.GetProperty("name").GetString() != "stellatide" ||
            client.GetProperty("title").GetString() != "StellaTide" ||
            client.GetProperty("version").GetString() != Program.VersionNumber.ToString() ||
            !capabilities.GetProperty("experimentalApi").GetBoolean() ||
            capabilities.GetProperty("optOutNotificationMethods").GetArrayLength() != 0)
            return 1;

        Console.Error.WriteLine(FakeCli.Marker);
        Console.WriteLine(FakeCli.Marker);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            id = hello.GetProperty("id").GetInt32(), result = new { userAgent = FakeCli.Marker }
        }));
        var ready = Read();
        if (ready.GetProperty("method").GetString() != "initialized" || ready.TryGetProperty("id", out _))
            return 1;
        var request = Read();
        if (request.GetProperty("method").GetString() != "account/usage/read" || request.TryGetProperty("params", out _))
            return 1;
        int id = request.GetProperty("id").GetInt32();
        const string hold = "hold:";
        if (mode.StartsWith(hold, StringComparison.Ordinal))
        {
            // Signal only after the real stdio request, without depending on startup timing.
            using var signal = new NamedPipeClientStream(".", mode[hold.Length..], PipeDirection.InOut,
                PipeOptions.CurrentUserOnly);
            signal.Connect(10_000);
            signal.Write(BitConverter.GetBytes(Environment.ProcessId));
            signal.Flush();
            if (signal.ReadByte() != 1) return 1;
        }
        if (mode is "sign-in" or "unsupported" or "network")
        {
            var error = new
            {
                code = mode switch { "sign-in" => 401, "unsupported" => -32601, _ => -1 },
                message = mode == "network" ? "Network failure" : FakeCli.Marker
            };
            Console.WriteLine(JsonSerializer.Serialize(new { id, error }));
        }
        else if (mode is "empty-same" or "empty-other")
        {
            var result = new { accountId = mode == "empty-same" ? FakeCli.Marker : "another" };
            Console.WriteLine(JsonSerializer.Serialize(new { id, result }));
        }
        else
        {
            object result = mode == "empty" ? new { } : new
            {
                accountId = mode switch { "other-account" => "another", "no-account" => null, _ => FakeCli.Marker },
                summary = new { lifetimeTokens = 123456789L },
                dailyUsageBuckets = new[]
                {
                    new { startDate = "2026-02-02", tokens = 17 },
                    new { startDate = "2026-02-01", tokens = 0 }
                }
            };
            Console.WriteLine(JsonSerializer.Serialize(new { id, result }));
        }
        Console.ReadLine();
        return 0;
    }

    private static JsonElement Read() => JsonSerializer.Deserialize<JsonElement>(Console.ReadLine()!);
}
