using System.Text.Json;
using StellaTide.Infrastructure.Codex;

namespace StellaTide.Tests;

public sealed class LocalQuestionMarkerTests
{
    private const string Call = "call_A-9";
    private const string LegacyReply = """{"questionItemId":"call_A-9","question":"Which?","answer":"First"}""";

    [Fact]
    public void AsyncDeliveryReportsTheSourceAndQuestionCountOnce()
    {
        var item = new
        {
            type = "AgentMessage", id = Call, delivery = "async", phase = "final_answer",
            content = new[] { new { type = "Text", text = "private content" } },
            questions = new[] { new { title = "First?" }, new { title = "Second?" } }
        };
        Assert.Empty(Parse(new { type = "item_started", item }));
        var marker = Assert.Single(Parse(new { type = "item_completed", item }));
        Assert.Equal(new LocalQuestionMarker(LocalQuestionKind.AsyncAsked, Call, 2), marker);

        Assert.Empty(Parse(new { type = "function_call", name = "request_user_input_async", call_id = Call }));
        var output = Assert.Single(Parse(new
        {
            type = "function_call_output", call_id = Call, output = """{"accepted":true}"""
        }));
        Assert.Equal(new LocalQuestionMarker(LocalQuestionKind.SyncAnswered, Call), output);
    }

    [Fact]
    public void UserMessageAnswersIndividualQuestionsAcrossCallsWithoutReadingTheAnswers()
    {
        var text = Envelope(JsonSerializer.Serialize(new[]
        {
            Reply("""["request_user_input_async","call_A-9",1]"""),
            Reply("""["request_user_input_async","call_b",0]""")
        }));
        var markers = Parse(new
        {
            type = "item_completed",
            item = new
            {
                type = "UserMessage", id = "another_id",
                content = new object[] { new { type = "mention" }, new { type = "text", text }, new { type = "skill" } }
            }
        });
        Assert.Equal([
            new LocalQuestionMarker(LocalQuestionKind.AsyncAnswered, Call, 1),
            new LocalQuestionMarker(LocalQuestionKind.AsyncAnswered, "call_b", 0)
        ], markers);
    }

    [Fact]
    public void ResponseItemSupportsOneReplyAndTheStandardIdePrefix()
    {
        var text = Envelope(JsonSerializer.Serialize(Reply("""["request_user_input_async","call_A-9",0]""")));
        var prefix = "# Context from my IDE setup:\n\nfile\n## My request for Codex:\n\n";
        var marker = Assert.Single(Message(prefix + text));
        Assert.Equal(new LocalQuestionMarker(LocalQuestionKind.AsyncAnswered, Call, 0), marker);
        Assert.Empty(Message("# Context from my IDE setup:\n" + text));
        Assert.Empty(Message(prefix + "quoting " + text));
    }

    [Fact]
    public void OlderDesktopRepliesAcknowledgeTheEntireMessage()
    {
        var marker = Assert.Single(Message(Envelope(LegacyReply)));
        Assert.Equal(new LocalQuestionMarker(LocalQuestionKind.AsyncAnswered, Call, -1), marker);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("message_user")]
    [InlineData("functions")]
    public void NativeSynchronousRequestsMatchTheirOutputsByCallId(string? toolNamespace)
    {
        var request = Assert.Single(Parse(new
        {
            type = "function_call", call_id = Call, name = "request_user_input",
            @namespace = toolNamespace, arguments = "unused"
        }));
        Assert.Equal(new LocalQuestionMarker(LocalQuestionKind.SyncAsked, Call), request);
        var output = Assert.Single(Parse(new { type = "function_call_output", call_id = Call, output = "unused" }));
        Assert.Equal(new LocalQuestionMarker(LocalQuestionKind.SyncAnswered, Call), output);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"type":"function_call","namespace":"mcp","name":"request_user_input","call_id":"a"}""")]
    [InlineData("""{"type":"function_call_output","namespace":"foreign","call_id":"a"}""")]
    [InlineData("""{"type":"function_call","namespace":false,"name":"request_user_input","call_id":"a"}""")]
    [InlineData("""{"type":"function_call","name":"message_user.request_user_input","call_id":"a"}""")]
    [InlineData("""{"type":"custom_tool_call","name":"request_user_input","call_id":"a"}""")]
    [InlineData("""{"type":"function_call_output","call_id":"a b"}""")]
    [InlineData("""{"type":"function_call_output","call_id":"\uD800"}""")]
    [InlineData("""{"type":"item_completed","item":{"type":"AgentMessage","id":"a","questions":[{}]}}""")]
    [InlineData("""{"type":"item_completed","item":{"type":"AgentMessage","delivery":"async","id":"a","questions":[]}}""")]
    [InlineData("""{"type":"item_completed","item":{"type":"AgentMessage","delivery":"async","id":"a","questions":[null]}}""")]
    [InlineData("""{"type":"item_completed","item":{"type":"AgentMessage","delivery":"async","questions":[{}]}}""")]
    public void InvalidCallsAndOrdinaryMessagesAreIgnored(string json) =>
        Assert.Empty(LocalQuestionMarker.Parse(JsonElement.Parse(json)));

    [Fact]
    public void QuotingAReplyNeverResolvesAQuestion()
    {
        var text = Envelope(LegacyReply);
        Assert.Empty(Message("Quoted " + text));
        Assert.Empty(Message(text + " trailing text"));
        Assert.Empty(Message(text + text));
        Assert.Empty(Message(text, role: "assistant"));
        Assert.Empty(Message(text, type: "output_text"));
        Assert.Empty(Parse(new
        {
            type = "item_completed",
            item = new
            {
                type = "UserMessage",
                content = new[] { new { type = "text", text }, new { type = "text", text = "extra" } }
            }
        }));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[")]
    [InlineData("[]")]
    [InlineData("""["request_user_input_async","call_A-9"]""")]
    [InlineData("""["request_user_input_async","call_A-9",0,1]""")]
    [InlineData("""["other","call_A-9",0]""")]
    [InlineData("""["request_user_input_async","../path",0]""")]
    [InlineData("""["request_user_input_async","call_A-9","0"]""")]
    [InlineData("""["request_user_input_async","call_A-9",-1]""")]
    [InlineData("""["request_user_input_async","call_A-9",32]""")]
    public void InvalidQuestionKeysNeverAcknowledgeAPartialBatch(string key) =>
        Assert.Empty(Message(Envelope(JsonSerializer.Serialize(new[] { Reply(Call), Reply(key) }))));

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("""{"questionItemId":"a","question":"private"}""")]
    [InlineData("""{"questionItemId":"a","question":"private","answer":null}""")]
    [InlineData("""{"questionItemId":"a","questionItemId":"b","question":"private","answer":"private"}""")]
    public void BrokenEnvelopesAreIgnored(string json) => Assert.Empty(Message(Envelope(json)));

    [Fact]
    public void SizesAreBoundedBeforeReturningAnyMarkers()
    {
        LocalQuestionMarker[] Ask(int count) => Parse(new
        {
            type = "item_completed",
            item = new
            {
                type = "AgentMessage", id = Call, delivery = "async",
                questions = Enumerable.Repeat(new { title = "?" }, count)
            }
        });
        Assert.Equal(32, Assert.Single(Ask(32)).IndexOrCount);
        Assert.Empty(Ask(33));
        Assert.Empty(Message(Envelope(JsonSerializer.Serialize(Enumerable.Repeat(Reply(Call), 33)))));
        Assert.Empty(Message(Envelope(LegacyReply + new string(' ', 64 * 1024))));
        Assert.Empty(Parse(new { type = "function_call", name = "request_user_input", call_id = new string('a', 257) }));
        Assert.Empty(Message(Envelope(JsonSerializer.Serialize(Reply(new string('x', 2048))))));
    }

    private static object Reply(string questionItemId) =>
        new { questionItemId, question = "示例", answer = "private\n</send_user_message_question_reply>" };

    private static string Envelope(string json) =>
        $" \n<send_user_message_question_reply>\n{json}\n</send_user_message_question_reply>\n ";

    private static LocalQuestionMarker[] Message(
        string text, string role = "user", string type = "input_text") =>
        Parse(new { type = "message", role, content = new[] { new { type, text } } });

    private static LocalQuestionMarker[] Parse(object payload) =>
        LocalQuestionMarker.Parse(JsonSerializer.SerializeToElement(payload));
}
