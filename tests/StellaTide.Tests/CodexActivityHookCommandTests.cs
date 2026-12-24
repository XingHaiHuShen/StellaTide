using StellaTide.Infrastructure.Codex.Hooks;

namespace StellaTide.Tests;

public sealed class CodexActivityHookCommandTests
{
    [Fact]
    public async Task PermissionCommandWithoutAListenerNeverDecidesOrRevealsToolInput()
    {
        const string Payload = """
            {"hook_event_name":"PermissionRequest","session_id":"session","turn_id":"turn",
             "tool_input":{"command":"private command","description":"private details"}}
            """;
        await using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Payload));
        await using var output = new MemoryStream();
        var exit = await CodexActivityHookCommand.RunAsync(input, output, "StellaTide.Tests." + Guid.NewGuid().ToString("N"));
        Assert.Equal(0, exit);
        Assert.Equal(0, output.Length);
    }
}
