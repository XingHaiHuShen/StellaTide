using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace StellaTide.Infrastructure.Codex;

internal enum LocalQuestionKind { AsyncAsked, AsyncAnswered, SyncAsked, SyncAnswered }

internal readonly record struct LocalQuestionMarker(LocalQuestionKind Kind, string CallId, int IndexOrCount = 0)
{
    private const int MaxQuestions = 32;
    private const int MaxCallIdLength = 256;
    private const int MaxReplyBytes = 64 * 1024;
    private static readonly JsonDocumentOptions ReplyOptions = new() { AllowDuplicateProperties = false, MaxDepth = 8 };

    internal static LocalQuestionMarker[] Parse(JsonElement payload)
    {
        try
        {
            if (Matches(payload, "type", "item_completed") && payload.TryGetProperty("item", out var item))
            {
                if (Matches(item, "type", "AgentMessage") && Matches(item, "delivery", "async") &&
                    item.TryGetProperty("questions", out var questions) && questions.ValueKind == JsonValueKind.Array &&
                    questions.GetArrayLength() is > 0 and <= MaxQuestions &&
                    questions.EnumerateArray().All(question => question.ValueKind == JsonValueKind.Object) &&
                    item.TryGetProperty("id", out var id) && ReadCallId(id) is { } source)
                {
                    return [new(LocalQuestionKind.AsyncAsked, source, questions.GetArrayLength())];
                }
                return Matches(item, "type", "UserMessage") ? ReadMessage(item, "text") : [];
            }
            if (Matches(payload, "type", "message") && Matches(payload, "role", "user"))
            {
                return ReadMessage(payload, "input_text");
            }

            // An async tool returns immediately. Only a matching synchronous call can use an output as its reply.
            var output = Matches(payload, "type", "function_call_output");
            var request = Matches(payload, "type", "function_call") && Matches(payload, "name", "request_user_input");
            if (!(request || output) || !HasNativeNamespace(payload) ||
                !payload.TryGetProperty("call_id", out var call) || ReadCallId(call) is not { } callId)
            {
                return [];
            }
            return [new(output ? LocalQuestionKind.SyncAnswered : LocalQuestionKind.SyncAsked, callId)];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Ignore corrupt nested JSON and invalid string escapes without logging message content.
            return [];
        }
    }

    private static LocalQuestionMarker[] ReadMessage(JsonElement message, string textType)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array ||
            content.GetArrayLength() is 0 or > MaxQuestions)
        {
            return [];
        }
        JsonElement text = default;
        foreach (var part in content.EnumerateArray())
        {
            if (textType == "text" && (Matches(part, "type", "skill") || Matches(part, "type", "mention")))
            {
                continue;
            }
            if (text.ValueKind != JsonValueKind.Undefined || !Matches(part, "type", textType) ||
                !part.TryGetProperty("text", out text) || text.ValueKind != JsonValueKind.String)
            {
                return [];
            }
        }
        if (text.ValueKind != JsonValueKind.String)
        {
            return [];
        }

        // Check the marker before unescaping. Never materialize the message or answers as strings.
        var raw = JsonMarshal.GetRawUtf8Value(text);
        if (raw.Length > MaxReplyBytes || raw.IndexOf("send_user_message_question_reply"u8) < 0)
        {
            return [];
        }
        var reader = new Utf8JsonReader(raw);
        reader.Read();
        var buffer = ArrayPool<byte>.Shared.Rent(raw.Length);
        try
        {
            return ReadEnvelope(buffer.AsMemory(0, reader.CopyString(buffer)));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static LocalQuestionMarker[] ReadEnvelope(ReadOnlyMemory<byte> text)
    {
        var whitespace = " \t\r\n"u8;
        text = text.Trim(whitespace);
        if (text.Span.StartsWith("# Context from my IDE setup:\n"u8))
        {
            var separator = "\n## My request for Codex:\n"u8;
            var split = text.Span.LastIndexOf(separator);
            if (split < 0)
            {
                return [];
            }
            text = text[(split + separator.Length)..].Trim(whitespace);
        }
        var start = "<send_user_message_question_reply>"u8;
        var end = "</send_user_message_question_reply>"u8;
        if (!text.Span.StartsWith(start) || !text.Span.EndsWith(end))
        {
            return [];
        }
        using var document = JsonDocument.Parse(text[start.Length..^end.Length], ReplyOptions);
        var replies = document.RootElement;
        if (replies.ValueKind == JsonValueKind.Object)
        {
            return ReadReply(replies) is { } single ? [single] : [];
        }
        if (replies.ValueKind != JsonValueKind.Array || replies.GetArrayLength() is 0 or > MaxQuestions)
        {
            return [];
        }
        var markers = new LocalQuestionMarker[replies.GetArrayLength()];
        for (var i = 0; i < markers.Length; i++)
        {
            if (ReadReply(replies[i]) is not { } marker)
            {
                return [];
            }
            markers[i] = marker;
        }
        return markers;
    }

    private static LocalQuestionMarker? ReadReply(JsonElement reply)
    {
        if (reply.ValueKind != JsonValueKind.Object ||
            !reply.TryGetProperty("questionItemId", out var id) || id.ValueKind != JsonValueKind.String ||
            JsonMarshal.GetRawUtf8Value(id).Length > 1024 ||
            !reply.TryGetProperty("question", out var question) || question.ValueKind != JsonValueKind.String ||
            !reply.TryGetProperty("answer", out var answer) || answer.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        var key = id.GetString()!;
        // Older desktop clients acknowledge every question in a message with the source ID alone.
        if (ValidId(key))
        {
            return new(LocalQuestionKind.AsyncAnswered, key, -1);
        }
        if (!key.StartsWith('['))
        {
            return null;
        }
        using var document = JsonDocument.Parse(key, ReplyOptions);
        var tuple = document.RootElement;
        return tuple.ValueKind == JsonValueKind.Array && tuple.GetArrayLength() == 3 &&
            tuple[0].ValueKind == JsonValueKind.String && tuple[0].ValueEquals("request_user_input_async") &&
            ReadCallId(tuple[1]) is { } source && tuple[2].ValueKind == JsonValueKind.Number &&
            tuple[2].TryGetInt32(out var index) && index is >= 0 and < MaxQuestions
                ? new(LocalQuestionKind.AsyncAnswered, source, index) : null;
    }

    private static string? ReadCallId(JsonElement id) =>
        id.ValueKind == JsonValueKind.String && JsonMarshal.GetRawUtf8Value(id).Length <= 6 * MaxCallIdLength + 2 &&
        id.GetString() is { } value && ValidId(value) ? value : null;

    private static bool ValidId(string value) =>
        value.Length is > 0 and <= MaxCallIdLength && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static bool HasNativeNamespace(JsonElement payload) =>
        !payload.TryGetProperty("namespace", out var ns) || ns.ValueKind == JsonValueKind.Null ||
        ns.ValueKind == JsonValueKind.String && (ns.ValueEquals("message_user") || ns.ValueEquals("functions"));

    private static bool Matches(JsonElement element, string name, string value) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String && property.ValueEquals(value);
}
