using System.Globalization;
using System.Text.Json;
using CodexUsageWidget.Domain;

namespace CodexUsageWidget.Infrastructure.Codex;

public static class CodexTokenUsageParser
{
    public static TokenActivitySummary? Parse(JsonElement result)
    {
        var summary = ReadProperty(result, "summary");
        var dailyUsage = ParseDailyUsage(result);
        var parsed = new TokenActivitySummary(
            ReadInt64(summary, "lifetimeTokens"),
            ReadInt64(summary, "peakDailyTokens"),
            ReadInt64(summary, "longestRunningTurnSec"),
            ReadInt64(summary, "currentStreakDays"),
            ReadInt64(summary, "longestStreakDays"),
            dailyUsage);

        return parsed.LifetimeTokens is null &&
               parsed.PeakDailyTokens is null &&
               parsed.LongestRunningTurnSeconds is null &&
               parsed.CurrentStreakDays is null &&
               parsed.LongestStreakDays is null &&
               dailyUsage.Length == 0
            ? null
            : parsed;
    }

    private static DailyTokenUsage[] ParseDailyUsage(JsonElement result)
    {
        var buckets = ReadProperty(result, "dailyUsageBuckets");
        if (buckets.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var usage = new Dictionary<DateOnly, long>();
        foreach (var bucket in buckets.EnumerateArray())
        {
            var dateText = ReadProperty(bucket, "startDate");
            if (dateText.ValueKind != JsonValueKind.String ||
                !DateOnly.TryParseExact(
                    dateText.GetString(),
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var date) ||
                ReadInt64(bucket, "tokens") is not { } tokens)
            {
                continue;
            }

            usage[date] = tokens;
        }

        return usage.OrderBy(item => item.Key)
            .Select(item => new DailyTokenUsage(item.Key, item.Value))
            .ToArray();
    }

    private static long? ReadInt64(JsonElement element, string propertyName)
    {
        var property = ReadProperty(element, propertyName);
        return property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var value) && value >= 0
            ? value
            : null;
    }

    private static JsonElement ReadProperty(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var property)
            ? property
            : default;
}
