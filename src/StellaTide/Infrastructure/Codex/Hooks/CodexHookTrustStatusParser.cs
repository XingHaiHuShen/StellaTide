using System.Text.Json;

namespace StellaTide.Infrastructure.Codex.Hooks;

internal static class CodexHookTrustStatusParser
{
    private static readonly CodexHookTrust Trust = new(CodexActivityHookDefinition.Current);

    public static CodexHookTrustEvaluation ParseLifecycle(JsonElement result) => Trust.ParseLifecycle(result);

    public static CodexHookTrustEvaluation ParsePermission(JsonElement result) => Trust.ParsePermission(result);
}
