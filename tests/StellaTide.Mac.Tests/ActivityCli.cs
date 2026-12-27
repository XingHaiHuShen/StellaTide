using System.Text;
using System.Text.Json;
using StellaTide.MacCheck.Tests;

namespace StellaTide.Mac.Tests;

// A real stdio child, launched by FakeCli. Probes expose the child process ID
// and the count of deliberately held replies without a file or a live Codex.
internal static class ActivityCli
{
    internal const string ThreadId = "00112233-4455-7677-8899-aabbccddeeff";
    private const string Other = "11112233-4455-7677-8899-aabbccddeeff";

    internal static int Run(string mode)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var hello = JsonSerializer.Deserialize<JsonElement>(Console.ReadLine()!);
        if (mode == "unpaired")
        {
            var other = JsonSerializer.Deserialize<JsonElement>(Console.ReadLine()!);
            Console.WriteLine("""{"method":"\uD800"}""");
            Console.WriteLine("{\"id\":" + hello.GetProperty("id").GetRawText() +
                ",\"error\":{\"message\":\"\\uD800\"}}");
            Reply(other.GetProperty("id").GetInt32(), new { ok = true });
            Console.ReadLine();
            return 0;
        }
        var options = hello.GetProperty("params");
        if (hello.GetProperty("method").GetString() != "initialize" ||
            options.GetProperty("clientInfo").GetProperty("version").GetString() != Program.VersionNumber.ToString() ||
            !options.GetProperty("capabilities").GetProperty("experimentalApi").GetBoolean())
            return 1;

        Console.Error.WriteLine(FakeCli.Marker);
        Console.WriteLine(FakeCli.Marker);
        Console.WriteLine(JsonSerializer.Serialize(new { method = FakeCli.Marker }));
        Reply(hello.GetProperty("id").GetInt32(), new { userAgent = FakeCli.Marker });
        var ready = JsonSerializer.Deserialize<JsonElement>(Console.ReadLine()!);
        if (ready.GetProperty("method").GetString() != "initialized" || ready.TryGetProperty("id", out _))
            return 1;

        var held = new List<int>();
        int lookups = 0;
        while (Console.ReadLine() is { } line)
        {
            var request = JsonSerializer.Deserialize<JsonElement>(line);
            int id = request.GetProperty("id").GetInt32();
            var method = request.GetProperty("method").GetString();
            if (method == "hooks/list")
            {
                if (request.TryGetProperty("params", out var fields) && fields.TryGetProperty("release", out _))
                {
                    foreach (int pending in held) Reply(pending, ThreadList("late"));
                    held.Clear();
                }
                else if (mode == "hold-trust") continue;
                Reply(id, new { pid = Environment.ProcessId, pending = held.Count });
                continue;
            }
            if (mode == "close") return 1;
            if (mode.StartsWith("noise-", StringComparison.Ordinal))
            {
                if (held.Count == 0)
                {
                    held.Add(id);
                    continue;
                }
                Console.WriteLine("[]");
                Console.WriteLine("null");
                Console.WriteLine("42");
                Console.WriteLine(JsonSerializer.Serialize(new { id = id.ToString(System.Globalization.CultureInfo.InvariantCulture), result = FakeCli.Marker }));
                Console.WriteLine("""{"method":23}""");
                int broken = held.Single();
                Console.WriteLine(mode switch
                {
                    "noise-error" => JsonSerializer.Serialize(new { id = broken, error = FakeCli.Marker }),
                    "noise-message" => JsonSerializer.Serialize(new { id = broken, error = new { message = 5 } }),
                    _ => JsonSerializer.Serialize(new { id = broken })
                });
                Reply(id, ThreadList("unaffected"));
                held.Clear();
                continue;
            }
            if (mode == "hold")
            {
                held.Add(id);
                continue;
            }
            if (mode is "unloaded" or "different" or "private")
            {
                string message = mode switch
                {
                    "unloaded" => "thread not loaded: " + ThreadId,
                    "different" => "thread not loaded: " + Other,
                    _ => FakeCli.Marker
                };
                Console.WriteLine(JsonSerializer.Serialize(new { id, error = new { code = -32600, message } }));
                continue;
            }

            var args = request.GetProperty("params");
            if (method == "thread/list" && args.GetProperty("useStateDbOnly").GetBoolean() &&
                args.GetProperty("includedThreadIds")[0].GetString() == ThreadId)
                Reply(id, ThreadList("Name " + ++lookups));
            else if (method == "thread/turns/list" && args.GetProperty("threadId").GetString() == ThreadId &&
                args.GetProperty("itemsView").GetString() == "notLoaded")
                Reply(id, new { data = new[] { new { id = "turn", status = "completed", completedAt = 1789463298 } } });
            else return 1;
        }
        return 0;
    }

    private static object ThreadList(string name) => new
    {
        data = new[] { new { id = ThreadId, name, source = "cli", preview = FakeCli.Marker } },
        readStates = new Dictionary<string, object> { [ThreadId] = new { revision = "r", firstUnread = (string?)null } }
    };

    private static void Reply(int id, object result) => Console.WriteLine(JsonSerializer.Serialize(new { id, result }));
}
