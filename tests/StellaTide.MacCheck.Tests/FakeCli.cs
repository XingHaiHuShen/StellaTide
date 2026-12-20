using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace StellaTide.MacCheck.Tests;

// Run this test assembly as the child. It has no dependency on an installed Codex.
internal static class FakeCli
{
    internal const string Marker = "synthetic-private-value";

    internal static ProcessStartInfo Launch(string scenario, params string[] arguments)
    {
        var start = CodexProbe.StartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            typeof(FakeCli).Assembly.Location);
        start.ArgumentList.Add(scenario);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is ["--inspect", _]) return await Program.Main(args);
        if (args is ["session", var directory, var mode])
        {
            var location = mode == "missing"
                ? new CliLocation(CliSource.Missing, null, false, false)
                : new CliLocation(CliSource.Path, "/private/" + Marker + "/codex", true, false);
            return await Program.RunAsync(location, directory, (file, argument) =>
            {
                if (mode == "cancel" || file != location.Executable) throw new InvalidOperationException();
                return argument switch
                {
                    "--version" => Launch("version"),
                    "app-server" => Launch(mode),
                    _ => throw new InvalidOperationException()
                };
            });
        }
        string scenario = args.Single();
        if (scenario.StartsWith("version", StringComparison.Ordinal))
        {
            Console.WriteLine(scenario switch
            {
                "version" => "codex-cli 0.123.4",
                "version-flood" => new string('v', 10_000),
                _ => "codex-cli 1.2.3 " + Marker
            });
            return 0;
        }
        Require("initialize", 1);
        if (scenario == "close") return 1;
        if (scenario == "init-timeout")
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            return 1;
        }
        if (scenario == "bad-init")
        {
            Console.WriteLine("""{"id":1,"result":null}""");
            Console.ReadLine();
            return 1;
        }
        if (scenario == "noise")
        {
            Console.Error.Write(Marker + new string('x', 192_000));
            Console.WriteLine(Marker);
            Console.WriteLine("""{"method":"unrelated","params":{"text":"synthetic-private-value"}}""");
            Console.WriteLine("""{"id":42,"result":null}""");
        }
        Console.WriteLine("""{"id":1,"result":{"userAgent":"synthetic-private-value"}}""");
        Require("initialized", null);
        Require("account/rateLimits/read", 2);
        if (scenario == "read-timeout")
        {
            for (int i = 0; i < 500; i++)
            {
                Console.WriteLine("""{"method":"noise"}""");
                await Task.Delay(50);
            }
            return 1;
        }
        string response = scenario switch
        {
            "weekly" => """{"result":{"rateLimits":{"primary":null,"secondary":{"usedPercent":0,"windowDurationMins":10080}}}}""",
            "both" => """{"result":{"rateLimitsByLimitId":{"codex":{"planType":"plus","primary":{"usedPercent":2,"windowDurationMins":300},"secondary":{"usedPercent":6,"windowDurationMins":10080,"resetsAt":1893456000}}}}}""",
            "model" => """{"result":{"rateLimitsByLimitId":{"model":{"primary":{"usedPercent":30}}}}}""",
            "other" => """{"result":{"rateLimits":{"primary":{"usedPercent":7,"windowDurationMins":15}}}}""",
            "bad-reply" => """{"result":{"rateLimits":null}}""",
            "no-windows" => """{"result":{"rateLimits":{"primary":null,"secondary":null}}}""",
            "unknown-window" => """{"result":{"rateLimits":{"primary":[]}}}""",
            "partial" => """{"result":{"rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":"37"},"secondary":{"usedPercent":2,"windowDurationMins":10080}}}}}""",
            "empty" => """{"result":{}}""",
            "unauthorized" => """{"error":{"code":401,"message":"synthetic-private-value"}}""",
            "authentication" => """{"error":{"code":-1,"message":"ChatGPT authentication is required"}}""",
            "network" => """{"error":{"code":-1,"message":"error sending request to synthetic-private-value"}}""",
            "port-number" => """{"error":{"code":-1,"message":"error sending request to test:4016"}}""",
            "request-id" => """{"error":{"code":-1,"message":"network failure id=14297"}}""",
            "negative-number" => """{"error":{"code":-326010,"message":"synthetic-private-value"}}""",
            "unavailable" => """{"error":{"code":-32601,"message":"synthetic-private-value"}}""",
            "throttle" => """{"error":{"code":429,"message":"synthetic-private-value"}}""",
            "unknown" => """{"error":{"code":-1,"message":"synthetic-private-value"}}""",
            _ => """{"result":{"accountId":"synthetic-private-value","rateLimits":{"primary":{"usedPercent":37.571,"windowDurationMins":300}},"rateLimitResetCredits":{"availableCount":8,"credits":[{"id":"synthetic-private-value","status":"available","grantedAt":10}]}}}"""
        };
        Console.WriteLine("{\"id\":2," + response[1..]);
        Console.ReadLine();
        return 0;
    }

    private static void Require(string method, int? expectedId)
    {
        using var request = JsonDocument.Parse(Console.ReadLine()!);
        var root = request.RootElement;
        int? id = root.TryGetProperty("id", out var field) ? field.GetInt32() : null;
        if (root.GetProperty("method").GetString() != method || id != expectedId)
        {
            throw new InvalidOperationException("Unexpected protocol message.");
        }
    }
}
