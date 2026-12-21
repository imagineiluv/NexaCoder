using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Llm;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Replies whose answer or tool call is only in the reasoning, as vLLM sends them when &lt;/think&gt; is missing.</summary>
    public class ReasoningRecoveryTests
    {
        const string Call = "<tool_call>\n{\"name\": \"read\", \"arguments\": {\"path\": \"a.cs\"}}\n</tool_call>";

        static string Chunk(string field, string text) => new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject { [field] = text } }),
        }.ToJsonString();

        static async Task<ChatResponse> SendAsync(string field, string text, string finish = "stop", bool thinkingOff = false)
        {
            var body = "data: " + Chunk(field, text) + "\n\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"" + finish + "\"}]}\n\ndata: [DONE]\n\n";
            var options = new LlmOptions();
            if (thinkingOff) options.ExtraBody = new JsonObject { ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false } };
            using var client = new OpenAiChatClient(options, new FakeHttpHandler(body));
            return await client.CompleteAsync(
                new ChatRequest { Messages = new[] { ChatMessage.User("go") }, Tools = new[] { new ToolDefinition("read", "", new JsonObject()) } },
                null, CancellationToken.None);
        }

        [Theory]
        [InlineData("reasoning_content", "I need the file.\n" + Call)]
        [InlineData("reasoning", "I need the file.\n" + Call + "\n")]
        [InlineData("content", "<think>I need the file.\n" + Call)]
        public async Task A_tool_call_at_the_end_of_the_reasoning_runs(string field, string text)
        {
            var response = await SendAsync(field, text);

            var call = Assert.Single(response.ToolCalls);
            Assert.Equal("read", call.Name);
            Assert.Contains("a.cs", call.Arguments);
            Assert.True(response.FromReasoning);
            Assert.True(response.ToolCallsFromText);
            Assert.Equal(Call, response.RawContent);
            Assert.Equal("I need the file.", response.Reasoning);
        }

        [Theory]
        [InlineData(Call + "\nNo, wait: grep is better here.")]
        [InlineData("<tool_call>\n{\"name\": \"read\", \"arguments\": {\"path\": \"a.cs\"}}")]
        [InlineData("<tool_call>\n{\"name\": \"no_such_tool\", \"arguments\": {}}\n</tool_call>")]
        [InlineData("{\"name\": \"read\", \"arguments\": {\"path\": \"a.cs\"}}")]
        public async Task Drafts_of_calls_are_left_alone(string reasoning)
        {
            var response = await SendAsync("reasoning_content", reasoning);
            Assert.Empty(response.ToolCalls);
            Assert.Equal("", response.Content);
            Assert.False(response.FromReasoning);
        }

        [Theory]
        [InlineData("Let me see.</think>\n\nIt returns 3.", "It returns 3.", "Let me see.")]
        [InlineData("Let me see.\n**Final answer:** It returns 3.\nAlways.", "It returns 3.\nAlways.", "Let me see.")]
        [InlineData("정리해 보자.\n최종 답변: 3입니다.", "3입니다.", "정리해 보자.")]
        public async Task A_marked_answer_is_taken_out_of_the_reasoning(string text, string answer, string reasoning)
        {
            var response = await SendAsync("reasoning_content", text);
            Assert.Equal(answer, response.Content);
            Assert.Equal(reasoning, response.Reasoning);
            Assert.True(response.FromReasoning);
        }

        [Fact]
        public async Task An_empty_reply_keeps_what_was_sent_and_received_without_the_messages()
        {
            var empty = await SendAsync("reasoning_content", "Hmm.");
            Assert.StartsWith("REQUEST {\"model\":\"local\",\"messages\":\"(1 left out)\"", empty.RawExchange);
            Assert.Contains("REPLY\ndata: ", empty.RawExchange);
            Assert.Contains("\"reasoning_content\":\"Hmm.\"", empty.RawExchange);
            Assert.EndsWith("data: [DONE]\n", empty.RawExchange);
            Assert.Null((await SendAsync("content", "Hi.")).RawExchange);
        }

        [Fact]
        public async Task Without_thinking_the_reasoning_field_holds_the_answer()
        {
            Assert.Equal("It returns 3.", (await SendAsync("reasoning_content", "It returns 3.", thinkingOff: true)).Content);

            // Thoughts stay thoughts: thinking is on, the model opened <think> itself, or it was cut off.
            Assert.Equal("", (await SendAsync("reasoning_content", "It returns 3.")).Content);
            Assert.Equal("", (await SendAsync("content", "<think>It returns 3.", thinkingOff: true)).Content);
            Assert.Equal("", (await SendAsync("reasoning_content", "It returns", "length", thinkingOff: true)).Content);
        }
    }
}
