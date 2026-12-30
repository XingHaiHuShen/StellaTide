using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Infrastructure.Codex;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

[CollectionDefinition("Synthetic reset transport", DisableParallelization = true)]
public sealed class SyntheticResetTransportCollectionDefinition;

[Collection("Synthetic reset transport")]
public sealed class WindowsResetConnectionRaceTests
{
    private const string Role = "STELLATIDE_TEST_RESET_ROLE";

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(false, true, null)]
    [InlineData(true, false, null)]
    [InlineData(false, false, "routing")]
    [InlineData(false, false, "missing")]
    [InlineData(false, false, "legacy")]
    [InlineData(false, false, "switch")]
    [InlineData(false, false, "unknown")]
    [InlineData(false, false, "duplicate")]
    public async Task CountOnlyResetRequiresTheConnectionThatReturnedThePreflight(
        bool reconnect, bool failFirstRead, string? boundary)
    {
        var exe = Path.ChangeExtension(typeof(DiagnosticCli).Assembly.Location, ".exe");
        Assert.True(File.Exists(exe));
        var previousPath = Environment.GetEnvironmentVariable(CodexExecutableLocator.OverrideVariable);
        var previousRole = Environment.GetEnvironmentVariable(Role);
        var temp = Directory.CreateTempSubdirectory("StellaTide.ResetTransport.");
        try
        {
            Environment.SetEnvironmentVariable(CodexExecutableLocator.OverrideVariable, exe);
            Environment.SetEnvironmentVariable(Role, "A");
            Assert.Equal(exe, CodexExecutableLocator.Resolve());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var token = timeout.Token;
            var session = new CodexAppServerSession();
            await using var monitor = new UsageMonitor(new CodexUsageProvider(session));
            var writes = new ConcurrentQueue<string>();
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.DiagnosticMessage += (_, text) =>
            {
                if (text == "Codex app-server stopped.") exited.TrySetResult();
            };
            session.NotificationReceived += (_, method) =>
            {
                if (method == "test/held") held.TrySetResult();
                if (method.StartsWith("test/write/", StringComparison.Ordinal)) writes.Enqueue(method);
            };
            await monitor.StartAsync(token);
            var original = monitor.AccountKey;
            var generation = monitor.AccountGeneration;
            Assert.NotNull(original);
            if (boundary is not null)
                await session.RequestAsync("test/nextRead", new { boundary }, token);
            if (failFirstRead)
                await session.RequestAsync("test/failNextRead", null, token);
            var journal = Path.Combine(temp.FullName, "attempts.json");
            IRateLimitResetConsumer consumer = new CodexRateLimitResetConsumer(session, new RateLimitResetAttemptStore(journal));
            Task? refresh = null;
            if (reconnect)
            {
                // Preflight completed on A. Keep the next ordinary quota read pending
                // after the transport reconnects, so the last published quota is still A.
                consumer = new Interleave(consumer, async ct =>
                {
                    Environment.SetEnvironmentVariable(Role, "B");
                    try { await session.RequestAsync("test/exit", null, ct); }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
                    await exited.Task.WaitAsync(ct);
                    refresh = monitor.RefreshAsync(ct);
                    await held.Task.WaitAsync(ct);
                    Assert.Equal(original, monitor.AccountKey);
                }, async () =>
                {
                    await session.RequestAsync("test/release", null, token);
                    await refresh!.WaitAsync(token);
                });
            }
            var result = await new RateLimitResetUseCase(consumer, monitor).UseAsync(null, token);
            if (reconnect)
            {
                Assert.True(held.Task.IsCompletedSuccessfully);
                Assert.NotEqual(original, monitor.AccountKey);
                Assert.Empty(writes);
                Assert.Equal(RateLimitResetUseStatus.AccountUnverified, result.Status);
                Assert.Equal("[]", File.ReadAllText(journal));
            }
            else if (boundary is not (null or "routing"))
            {
                Assert.Empty(writes);
                Assert.Equal(boundary == "missing" ? RateLimitResetUseStatus.NoCredit :
                    RateLimitResetUseStatus.AccountUnverified, result.Status);
                Assert.Equal(boundary == "missing", ReferenceEquals(generation, monitor.AccountGeneration));
            }
            else
            {
                Assert.Equal(["test/write/A"], writes);
                Assert.Equal(RateLimitResetUseStatus.Reset, result.Status);
                Assert.Same(generation, monitor.AccountGeneration);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(Role, previousRole);
            Environment.SetEnvironmentVariable(CodexExecutableLocator.OverrideVariable, previousPath);
            temp.Delete(recursive: true);
        }
    }

    private sealed class Interleave(IRateLimitResetConsumer inner, Func<CancellationToken, Task> before,
        Func<Task> after) : IRateLimitResetConsumer
    {
        public Task<RateLimitResetOutcome> ConsumeAsync(string? creditId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        async Task<RateLimitResetOutcome> IRateLimitResetConsumer.ConsumeAsync(
            string? creditId, ResetContext context, CancellationToken cancellationToken)
        {
            await before(cancellationToken);
            try { return await inner.ConsumeAsync(creditId, context, cancellationToken); }
            finally { await after(); }
        }
    }

    internal static int RunSyntheticServer()
    {
        var role = Environment.GetEnvironmentVariable(Role);
        if (role is not ("A" or "B")) return 1;
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(false);
        static void Reply(long id, object result) => Console.WriteLine(JsonSerializer.Serialize(new { id, result }));
        static void Notify(string method) => Console.WriteLine(JsonSerializer.Serialize(new { method }));
        var quota = new
        {
            accountId = role, rateLimitResetCredits = new { availableCount = 1 },
            rateLimits = new { secondary = new { usedPercent = 10, windowDurationMins = 10_080 } }
        };
        long? waiting = null;
        var hold = role == "B";
        var failNextRead = false;
        string? nextRead = null;
        while (Console.ReadLine() is { } line)
        {
            var request = JsonElement.Parse(line);
            if (!request.TryGetProperty("id", out var number)) continue;
            var id = number.GetInt64();
            switch (request.GetProperty("method").GetString())
            {
                case "initialize": Reply(id, new { }); break;
                case "test/exit": return 0;
                case "test/nextRead":
                    nextRead = request.GetProperty("params").GetProperty("boundary").GetString();
                    Reply(id, new { });
                    break;
                case "account/rateLimits/read" when nextRead is not null:
                    if (nextRead == "missing")
                        Reply(id, new { accountId = role, quota.rateLimitResetCredits });
                    else
                    {
                        Console.WriteLine(nextRead switch
                        {
                            "routing" => """{"method":"account/updated","params":{"reason":"workspaceRoutingReady"}}""",
                            "legacy" => """{"method":"account/updated"}""",
                            "switch" => """{"method":"account/updated","params":{"reason":null}}""",
                            "duplicate" => """{"method":"account/updated","params":{"reason":null,"reason":"workspaceRoutingReady"}}""",
                            _ => """{"method":"account/updated","params":{"reason":"futureValue"}}"""
                        });
                        Reply(id, quota);
                    }
                    nextRead = null;
                    break;
                case "test/failNextRead":
                    failNextRead = true;
                    Reply(id, new { });
                    break;
                case "account/rateLimits/read" when failNextRead:
                    failNextRead = false;
                    Console.WriteLine(JsonSerializer.Serialize(new { id, error = new { code = 503, message = "Unavailable" } }));
                    break;
                case "account/rateLimits/read" when hold:
                    waiting = id;
                    Notify("test/held");
                    break;
                case "account/rateLimits/read": Reply(id, quota); break;
                case "account/rateLimitResetCredit/consume":
                    Notify("test/write/" + role);
                    Reply(id, new { outcome = "reset" });
                    break;
                case "test/release":
                    hold = false;
                    if (waiting.HasValue) Reply(waiting.Value, quota);
                    Reply(id, new { });
                    break;
                default: return 2;
            }
        }
        return 0;
    }
}
