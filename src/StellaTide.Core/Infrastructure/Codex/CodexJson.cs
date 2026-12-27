using System.Text.Json;

namespace StellaTide.Infrastructure.Codex;

internal static class CodexJson
{
    // Decoding escapes is deferred until GetString. An unpaired surrogate
    // invalidates this field, not the other receipts or concurrent requests.
    internal static string? TextOrNull(this JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; }
    }
}
