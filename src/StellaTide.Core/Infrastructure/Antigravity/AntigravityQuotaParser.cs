using System.Text.Json;
using StellaTide.Domain;

namespace StellaTide.Infrastructure.Antigravity;

internal static class AntigravityQuotaParser
{
    private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false };

    internal static AntigravityQuota Parse(ReadOnlySpan<byte> utf8)
    {
        JsonElement root;
        try { root = JsonElement.Parse(utf8, Options); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Duplicate-key validation also decodes property names, including invalid escapes.
            throw new JsonException();
        }
        var command = Field(root, "command");
        var groups = Field(Field(command, "data"), "groups");
        if (Text(root, "status") != "SUCCESS" || Text(command, "name") != "usage" ||
            groups.ValueKind != JsonValueKind.Array)
            throw new JsonException();

        var gemini = new Group(AntigravityGroup.Gemini);
        var thirdParty = new Group(AntigravityGroup.ThirdParty);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        var reportedRows = false;
        foreach (var item in groups.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new JsonException();
            var name = Text(item, "name");
            var group = string.Equals(name, "Gemini Models", StringComparison.OrdinalIgnoreCase) ? gemini :
                string.Equals(name, "Claude and GPT models", StringComparison.OrdinalIgnoreCase) ? thirdParty : null;
            if (group != null) group.Occurrences++;

            var buckets = Field(item, "buckets");
            if (buckets.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) continue;
            if (buckets.ValueKind != JsonValueKind.Array) throw new JsonException();
            foreach (var row in buckets.EnumerateArray())
            {
                reportedRows = true;
                var id = Text(row, "id");
                if (id != null && !seen.Add(id)) duplicates.Add(id);
                group?.Add(row, id);
            }
        }
        var result = new AntigravityQuota(gemini.Finish(duplicates), thirdParty.Finish(duplicates));
        // Distinguish an empty plan from a changed or ambiguous response.
        // A single valid or explicitly disabled window is still useful.
        if (reportedRows && !result.Gemini.Concat(result.ThirdParty).Any(b => b.Available || b.Disabled))
            throw new JsonException();
        return result;
    }

    private sealed class Group(AntigravityGroup kind)
    {
        private AntigravityBucket? _fiveHours;
        private AntigravityBucket? _weekly;
        private bool _unknownWindow;
        internal int Occurrences { get; set; }

        internal void Add(JsonElement row, string? id)
        {
            switch (Text(row, "window"))
            {
                case "5h":
                    _fiveHours = Read(row, id, kind, AntigravityPeriod.FiveHours, _fiveHours != null);
                    break;
                case "weekly":
                    _weekly = Read(row, id, kind, AntigravityPeriod.Weekly, _weekly != null);
                    break;
                default:
                    _unknownWindow = true;
                    break;
            }
        }

        internal AntigravityBucket[] Finish(HashSet<string> duplicates)
        {
            if (Occurrences != 1) return [];
            // Only a confirmed weekly-only group may stand in for a missing five-hour choice.
            if (_fiveHours == null && _weekly != null && _unknownWindow)
                _fiveHours = Unavailable(AntigravityPeriod.FiveHours);
            return new[] { _fiveHours, _weekly }.OfType<AntigravityBucket>()
                .Select(bucket => duplicates.Contains(bucket.Id) ? Unavailable(bucket.Period) : bucket)
                .ToArray();
        }
    }

    private static AntigravityBucket Unavailable(AntigravityPeriod period, string id = "") =>
        new(id, period, null, null, null, false);

    private static AntigravityBucket Read(JsonElement row, string? id, AntigravityGroup group,
        AntigravityPeriod period, bool repeated)
    {
        if (repeated || string.IsNullOrEmpty(id) || id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            !MatchesKnownId(id, group, period)) return Unavailable(period);

        var disabled = Field(row, "disabled").ValueKind;
        if (disabled == JsonValueKind.True) return new(id, period, null, null, null, true);
        if (disabled is not (JsonValueKind.False or JsonValueKind.Undefined)) return Unavailable(period, id);

        var fraction = Field(row, "remaining_fraction");
        var amount = Field(row, "remaining_amount");
        var reset = ResetTime(Field(row, "reset_time"));
        if (fraction.ValueKind == JsonValueKind.Number && fraction.TryGetDouble(out var value) &&
            IsFraction(fraction, value) && amount.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return new(id, period, value, null, reset, false);
        if (amount.ValueKind == JsonValueKind.Number && amount.TryGetInt64(out var count) &&
            count >= 0 && fraction.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return new(id, period, null, count, reset, false);
        return Unavailable(period, id);
    }

    private static bool IsFraction(JsonElement fraction, double value)
    {
        if (value is > 0 and < 1) return true;
        if (value is not (0 or 1)) return false;
        // A rounded endpoint must be exact. Underflow must not turn a nonzero reading into "exhausted".
        var digits = fraction.GetRawText().AsSpan();
        var exponent = digits.IndexOfAny('e', 'E');
        if (exponent >= 0) digits = digits[..exponent];
        return value == 0
            ? !digits.ContainsAnyInRange('1', '9')
            : digits.Count('1') == 1 && !digits.ContainsAnyInRange('2', '9');
    }

    // New opaque IDs can corroborate a named group and explicit window, never identify either alone.
    private static bool MatchesKnownId(string id, AntigravityGroup group, AntigravityPeriod period) => id switch
    {
        "gemini-5h" => group == AntigravityGroup.Gemini && period == AntigravityPeriod.FiveHours,
        "gemini-weekly" => group == AntigravityGroup.Gemini && period == AntigravityPeriod.Weekly,
        "3p-5h" => group == AntigravityGroup.ThirdParty && period == AntigravityPeriod.FiveHours,
        "3p-weekly" => group == AntigravityGroup.ThirdParty && period == AntigravityPeriod.Weekly,
        _ => true
    };

    private static DateTimeOffset? ResetTime(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String || !element.TryGetDateTimeOffset(out var date) ||
            date <= DateTimeOffset.UnixEpoch) return null;
        var text = element.GetString()!;
        return text.AsSpan(10).ContainsAny('Z', '+', '-') ? date : null;
    }

    private static JsonElement Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement item, string key)
    {
        var value = Field(item, key);
        if (value.ValueKind != JsonValueKind.String) return null;
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; }
    }
}
