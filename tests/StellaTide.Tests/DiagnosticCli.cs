using System.Text;
using System.Text.Json;

namespace StellaTide.Tests;

// Run this test assembly as a stdio child. Keep the real .cmd launch path
// without starting PowerShell and its JSON cmdlets inside the handshake deadline.
internal static class DiagnosticCli
{
    public static int Main(string[] args)
    {
        if (args is ["app-server"]) return WindowsResetConnectionRaceTests.RunSyntheticServer();
        if (args is not ["--diagnostic-cli"]) return 1;

        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(false);
        var directory = AppContext.BaseDirectory;
        // Use one reader for adjacent initialized and request messages.
        while (Console.ReadLine() is { } line)
        {
            var request = JsonElement.Parse(line);
            File.AppendAllText(Path.Combine(directory, "calls.txt"),
                request.GetProperty("method").GetString() + Environment.NewLine);
            if (request.TryGetProperty("id", out var id))
                Console.WriteLine(File.ReadAllText(Path.Combine(directory, $"{id.GetInt32()}.json")));
        }
        return 0;
    }
}
