using System.Diagnostics;
using System.IO.Pipes;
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
        string scenario = args is [var reset, _] && reset.StartsWith("reset-", StringComparison.Ordinal)
            ? reset : args.Single();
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
        if (scenario == "reset-legacy-handshake")
            Console.WriteLine("""{"method":"account/updated","params":{}}""");
        Console.WriteLine("""{"id":1,"result":{"userAgent":"synthetic-private-value"}}""");
        Require("initialized", null);
        Require("account/rateLimits/read", 2);
        if (scenario.StartsWith("reset-", StringComparison.Ordinal))
            return Reset(scenario, args.ElementAtOrDefault(1));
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
            "read-only-details" => CreditResponse(),
            "weekly" => """{"result":{"rateLimits":{"primary":null,"secondary":{"usedPercent":0,"windowDurationMins":10080}}}}""",
            "both" => """{"result":{"rateLimitsByLimitId":{"codex":{"planType":"plus","primary":{"usedPercent":2,"windowDurationMins":300},"secondary":{"usedPercent":6,"windowDurationMins":10080,"resetsAt":1893456000}}}}}""",
            "model" => """{"result":{"rateLimitsByLimitId":{"model":{"primary":{"usedPercent":30}}}}}""",
            "other" => """{"result":{"rateLimits":{"primary":{"usedPercent":7,"windowDurationMins":15}}}}""",
            "bad-reply" => """{"result":{"rateLimits":null}}""",
            "no-windows" => """{"result":{"rateLimits":{"primary":null,"secondary":null}}}""",
            "unknown-window" => """{"result":{"rateLimits":{"primary":[]}}}""",
            "partial" => """{"result":{"rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":"37"},"secondary":{"usedPercent":2,"windowDurationMins":10080}}}}}""",
            "broken-model" => """{"result":{"rateLimitsByLimitId":{"model":null,"codex":{"secondary":{"usedPercent":2,"windowDurationMins":10080}}}}}""",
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

    // A reset must follow its own preflight on this process. An ordinary
    // refresh may re-read once if the account changed during the read.
    private static int Reset(string scenario, string? trace)
    {
        const string card = "card-" + Marker;
        const string changed = """{"method":"account/updated","params":{}}""";
        if (scenario is "reset-switch" or "reset-switch-twice") Console.WriteLine(changed);
        if (scenario == "reset-null")
            Console.WriteLine("""{"method":"account/updated","params":{"reason":null}}""");
        if (scenario == "reset-routing")
            Console.WriteLine("""{"method":"account/updated","params":{"reason":"workspaceRoutingReady"}}""");
        if (scenario is "reset-missing" or "reset-empty" or "reset-malformed" or "reset-owner-empty")
        {
            object unavailable = scenario switch
            {
                "reset-missing" => new { accountId = "other" },
                "reset-malformed" => new { accountId = "other", rateLimits = new { primary = "bad" } },
                _ => new { accountId = scenario == "reset-owner-empty" ? Marker : "other", rateLimits = new { } }
            };
            Console.WriteLine(JsonSerializer.Serialize(new { id = 2, result = unavailable }));
            Console.ReadLine();
            return 0;
        }
        bool countOnly = scenario is "reset-count" or "reset-count-lost" or "reset-count-past";
        long? expires = scenario switch
        {
            "reset-permanent" => null,
            "reset-shifted" => 4070908810L,
            _ => 4070908800L
        };
        string[] ids = scenario switch
        {
            "reset-pair" or "reset-adjacent" => [card + "-2", card],
            "reset-removed" => [card + "-2"],
            _ => [card]
        };
        object credits = countOnly ? new { availableCount = 1 } : new
        {
            availableCount = ids.Length,
            credits = ids.Select(id => new
            {
                id, status = "available", resetType = "codexRateLimits", grantedAt = 10,
                expiresAt = scenario == "reset-adjacent" && id != card ? expires + 60 : expires
            })
        };
        object? secondary = scenario switch
        {
            "reset-partial" => new { usedPercent = "37" },
            "reset-bad-duration" => new { usedPercent = 37, windowDurationMins = "invalid" },
            "reset-bad-time" => new { usedPercent = 37, resetsAt = "invalid" },
            "reset-overflow" => new { usedPercent = 101 },
            _ => null
        };
        var result = new
        {
            accountId = scenario switch { "reset-no-account" => null, "reset-other-account" => "other", _ => Marker },
            rateLimits = new
            {
                primary = new { usedPercent = 20, windowDurationMins = 300, resetsAt = scenario == "reset-count-past" ? 10 : (int?)null },
                secondary
            },
            rateLimitResetCredits = credits
        };
        Console.WriteLine(JsonSerializer.Serialize(new { id = 2, result }));
        if (scenario == "reset-watch")
        {
            // The test controls the instant of a disconnect or an account round-trip.
            using var pipe = new NamedPipeClientStream(".", trace!, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(10_000);
            pipe.Write(BitConverter.GetBytes(Environment.ProcessId));
            pipe.Flush();
            if (pipe.ReadByte() != 1) return 0;
            Console.WriteLine(changed);
            Console.WriteLine(changed);
            trace = null;
        }
        if (Console.ReadLine() is not { } line) return 0;
        var request = JsonSerializer.Deserialize<JsonElement>(line);
        if (scenario is "reset-switch" or "reset-switch-twice" or "reset-null" &&
            request.GetProperty("method").GetString() == "account/rateLimits/read")
        {
            if (scenario == "reset-switch-twice") Console.WriteLine(changed);
            Console.WriteLine(JsonSerializer.Serialize(new { id = 3, result }));
            Console.ReadLine();
            return 0;
        }
        if (request.GetProperty("method").GetString() != "account/rateLimitResetCredit/consume" ||
            request.GetProperty("id").GetInt32() != 3) return 1;
        var fields = request.GetProperty("params");
        if (trace is not null) File.AppendAllText(trace, fields.GetRawText() + Environment.NewLine);
        bool next = countOnly || scenario == "reset-count-retry";
        if (fields.EnumerateObject().Count() != (next ? 1 : 2) ||
            string.IsNullOrWhiteSpace(fields.GetProperty("idempotencyKey").GetString()) ||
            (!next && !ids.Contains(fields.GetProperty("creditId").GetString()))) return 1;
        if (scenario is "reset-disconnect" or "reset-count-lost" ||
            scenario == "reset-adjacent" && fields.GetProperty("creditId").GetString() == card) return 0;
        if (scenario == "reset-inflight")
        {
            // Leave the request unacknowledged until the old host cancels it.
            Console.ReadLine();
            return 0;
        }
        if (scenario == "reset-error")
            Console.WriteLine(JsonSerializer.Serialize(new { id = 3, error = new { code = -1, message = Marker } }));
        else
        {
            string outcome = scenario switch
            {
                "reset-no-credit" => "noCredit",
                "reset-already" => "alreadyRedeemed",
                "reset-nothing" => "nothingToReset",
                "reset-unknown" => Marker,
                _ => "reset"
            };
            Console.WriteLine(JsonSerializer.Serialize(new { id = 3, result = new { outcome } }));
        }
        Console.ReadLine();
        return 0;
    }

    private static string CreditResponse() => JsonSerializer.Serialize(new
    {
        result = new
        {
            accountId = Marker,
            rateLimitsByLimitId = new
            {
                codex = new
                {
                    primary = new { usedPercent = 20, windowDurationMins = 300 },
                    credits = new { hasCredits = true, unlimited = false, balance = "13579.24" },
                    individualLimit = new { used = "864.25", limit = "5000", remainingPercent = 83, resetsAt = 4070908800L },
                    rateLimitReachedType = Marker, spendControlReached = true
                },
                named = new
                {
                    limitId = "named-" + Marker, limitName = "Preview 42",
                    primary = new { usedPercent = 7, windowDurationMins = 10080 }
                },
                unnamed = new { limitId = "unnamed_" + Marker, primary = new { usedPercent = 63 } }
            },
            rateLimitResetCredits = new
            {
                availableCount = 2,
                credits = new[]
                {
                    new { id = "card-" + Marker, status = "available", resetType = "codexRateLimits",
                        grantedAt = 10, expiresAt = 4070908800L, title = Marker, description = Marker }
                }
            }
        }
    });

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
