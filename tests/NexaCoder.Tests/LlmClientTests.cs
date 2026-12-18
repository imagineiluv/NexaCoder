using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class LlmClientTests
    {
        static readonly ToolDefinition ReadTool = new("read", "Read a file", Schema.Object(("path", Schema.String("path"), true)));

        static string Sse(params string[] events) => string.Concat(events.Select(e => "data: " + e + "\n\n")) + "data: [DONE]\n\n";

        sealed class Recorder : IStreamObserver
        {
            public string Text = "";
            public string Reasoning = "";
            public void OnTextDelta(string text) => Text += text;
            public void OnReasoningDelta(string text) => Reasoning += text;
        }

        [Fact]
        public async Task Streams_text_and_accumulates_tool_call_deltas_by_index()
        {
            var body = Sse(
                "{\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"Let me \"}}]}",
                "{\"choices\":[{\"delta\":{\"content\":\"look.\"}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"read\",\"arguments\":\"\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\\\"pa\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"th\\\": \\\"a.cs\\\"}\"}}]}}]}",
                "{\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":1,\"id\":\"call_2\",\"function\":{\"name\":\"read\",\"arguments\":\"{\\\"path\\\":\\\"b.cs\\\"}\"}}]}}]}",
                "{\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}",
                "{\"choices\":[],\"usage\":{\"prompt_tokens\":120,\"completion_tokens\":30}}");
            var handler = new FakeHttpHandler(body);
            using var client = new OpenAiChatClient(new LlmOptions(), handler);
            var recorder = new Recorder();

            var response = await client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") }, Tools = new ToolDefinition[] { ReadTool } }, recorder, CancellationToken.None);

            Assert.Equal("Let me look.", response.Content);
            Assert.Equal("Let me look.", recorder.Text);
            Assert.Equal(2, response.ToolCalls.Count);
            Assert.Equal(new ToolCall("call_1", "read", "{\"path\": \"a.cs\"}"), response.ToolCalls[0]);
            Assert.Equal("b.cs", JsonNode.Parse(response.ToolCalls[1].Arguments)!["path"]!.ToString());
            Assert.Equal("tool_calls", response.FinishReason);
            Assert.Equal(new TokenUsage(120, 30), response.Usage);
            Assert.False(response.ToolCallsFromText);
        }

        [Fact]
        public async Task Reads_an_sglang_stream_with_null_fields_reasoning_and_tool_calls()
        {
            // SGLang (--tool-call-parser, --reasoning-parser) writes every field of its models, null when unset;
            // the id and name come only in the first chunk of a call, later argument chunks have them null.
            const string Head = "{\"id\":\"5c1f\",\"object\":\"chat.completion.chunk\",\"created\":1765950000,\"model\":\"qwen3-coder\",\"choices\":[{\"index\":0,\"delta\":";
            const string NoUsage = ",\"logprobs\":null,\"finish_reason\":null,\"matched_stop\":null}],\"usage\":null}";
            var body = Sse(
                Head + "{\"role\":\"assistant\",\"content\":\"\",\"reasoning_content\":null,\"tool_calls\":null}" + NoUsage,
                Head + "{\"role\":null,\"content\":null,\"reasoning_content\":\"Need the file first.\",\"tool_calls\":null}" + NoUsage,
                Head + "{\"role\":null,\"content\":\"Reading a.cs.\",\"reasoning_content\":null,\"tool_calls\":null}" + NoUsage,
                Head + "{\"role\":null,\"content\":null,\"reasoning_content\":null,\"tool_calls\":[{\"id\":\"call_9a3b\",\"index\":0,\"type\":\"function\",\"function\":{\"name\":\"read\",\"arguments\":\"\"}}]}" + NoUsage,
                Head + "{\"role\":null,\"content\":null,\"reasoning_content\":null,\"tool_calls\":[{\"id\":null,\"index\":0,\"type\":\"function\",\"function\":{\"name\":null,\"arguments\":\"{\\\"path\\\": \"}}]}" + NoUsage,
                Head + "{\"role\":null,\"content\":null,\"reasoning_content\":null,\"tool_calls\":[{\"id\":null,\"index\":0,\"type\":\"function\",\"function\":{\"name\":null,\"arguments\":\"\\\"a.cs\\\"}\"}}]}" + NoUsage,
                Head + "{\"role\":null,\"content\":null,\"reasoning_content\":null,\"tool_calls\":null},\"logprobs\":null,\"finish_reason\":\"tool_calls\",\"matched_stop\":null}],\"usage\":null}",
                "{\"id\":\"5c1f\",\"object\":\"chat.completion.chunk\",\"created\":1765950000,\"model\":\"qwen3-coder\",\"choices\":[],\"usage\":{\"prompt_tokens\":900,\"total_tokens\":930,\"completion_tokens\":30,\"prompt_tokens_details\":null}}");
            using var client = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(body));
            var recorder = new Recorder();

            var response = await client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") }, Tools = new ToolDefinition[] { ReadTool } }, recorder, CancellationToken.None);

            Assert.Equal("Reading a.cs.", response.Content);
            Assert.Equal("Reading a.cs.", recorder.Text);
            Assert.Equal("Need the file first.", response.Reasoning);
            Assert.Equal(new ToolCall("call_9a3b", "read", "{\"path\": \"a.cs\"}"), Assert.Single(response.ToolCalls));
            Assert.Equal("tool_calls", response.FinishReason);
            Assert.Equal(new TokenUsage(900, 30), response.Usage);
            Assert.False(response.ToolCallsFromText);
        }

        [Fact]
        public async Task Separates_think_tags_split_across_chunks_and_reasoning_content()
        {
            var body = Sse(
                "{\"choices\":[{\"delta\":{\"reasoning_content\":\"plan A. \"}}]}",
                "{\"choices\":[{\"delta\":{\"content\":\"<thi\"}}]}",
                "{\"choices\":[{\"delta\":{\"content\":\"nk>hidden</th\"}}]}",
                "{\"choices\":[{\"delta\":{\"content\":\"ink>Answer\"}}]}");
            using var client = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(body));
            var recorder = new Recorder();

            var response = await client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") } }, recorder, CancellationToken.None);

            Assert.Equal("Answer", response.Content);
            Assert.Equal("Answer", recorder.Text);
            Assert.Equal("plan A. hidden", response.Reasoning);
        }

        [Fact]
        public async Task Close_tag_without_open_tag_moves_text_to_reasoning()
        {
            var body = Sse("{\"choices\":[{\"delta\":{\"content\":\"thinking here</think>\\n\\nFinal\"}}]}");
            using var client = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(body));

            var response = await client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") } }, null, CancellationToken.None);

            Assert.Equal("Final", response.Content);
            Assert.Equal("thinking here", response.Reasoning);
        }

        [Fact]
        public async Task Parses_tool_calls_written_as_text()
        {
            var body = Sse(
                "{\"choices\":[{\"delta\":{\"content\":\"I'll read it.\\n<tool\"}}]}",
                "{\"choices\":[{\"delta\":{\"content\":\"_call>\\n{\\\"name\\\": \\\"read\\\", \\\"arguments\\\": {\\\"path\\\": \\\"x.cs\\\"}}\\n</tool_call>\"}}]}");
            using var client = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(body));
            var recorder = new Recorder();

            var response = await client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") }, Tools = new ToolDefinition[] { ReadTool } }, recorder, CancellationToken.None);

            Assert.Equal("I'll read it.\n", recorder.Text); // the markup is not shown while streaming
            Assert.True(response.ToolCallsFromText);
            var call = Assert.Single(response.ToolCalls);
            Assert.Equal("read", call.Name);
            Assert.Equal("I'll read it.", response.Content);
            Assert.Contains("<tool_call>", response.RawContent);
            Assert.Matches("^[A-Za-z0-9]{9}$", call.Id);
        }

        [Fact]
        public async Task Text_that_only_resembles_a_marker_is_still_shown()
        {
            var body = Sse(
                "{\"choices\":[{\"delta\":{\"content\":\"a <tool\"}}]}",
                "{\"choices\":[{\"delta\":{\"content\":\"box> b <func\"}}]}");
            using var client = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(body));
            var recorder = new Recorder();

            await client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") } }, recorder, CancellationToken.None);

            Assert.Equal("a <toolbox> b <func", recorder.Text);
        }

        [Fact]
        public async Task Handles_non_streaming_json_response()
        {
            var json = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"x1\",\"type\":\"function\",\"function\":{\"name\":\"read\",\"arguments\":{\"path\":\"a.cs\"}}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":2}}";
            using var client = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(json, "application/json"));

            var response = await client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") }, Tools = new ToolDefinition[] { ReadTool } }, null, CancellationToken.None);

            var call = Assert.Single(response.ToolCalls);
            Assert.Equal("a.cs", JsonNode.Parse(call.Arguments)!["path"]!.ToString());
        }

        [Fact]
        public async Task Http_error_becomes_llm_exception_with_server_message()
        {
            var handler = new FakeHttpHandler("{\"error\":{\"message\":\"the request exceeds the available context size\"}}", "application/json", System.Net.HttpStatusCode.BadRequest);
            using var client = new OpenAiChatClient(new LlmOptions(), handler);

            var ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") } }, null, CancellationToken.None));

            Assert.Equal(400, ex.StatusCode);
            Assert.True(ex.IsContextOverflow);
            Assert.False(ex.IsTransient);
        }

        [Fact]
        public async Task Sglang_and_vllm_error_body_gives_its_message()
        {
            var handler = new FakeHttpHandler(
                "{\"object\":\"error\",\"message\":\"The input (40000 tokens) is longer than the model's context length (32768 tokens).\",\"type\":\"BadRequestError\",\"param\":null,\"code\":400}",
                "application/json", System.Net.HttpStatusCode.BadRequest);
            using var client = new OpenAiChatClient(new LlmOptions(), handler);

            var ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") } }, null, CancellationToken.None));

            Assert.Equal("HTTP 400: The input (40000 tokens) is longer than the model's context length (32768 tokens).", ex.Message);
            Assert.True(ex.IsContextOverflow);
        }

        // What vLLM writes into the stream when gpt-oss does not stop at <|call|> (200012) and its harmony parser expects <|start|> (200006).
        const string HarmonyErrorEvent = "{\"error\":{\"object\":\"error\",\"message\":\"Unexpected token 200012 while expecting start token 200006\",\"type\":\"InternalServerError\",\"param\":null,\"code\":500}}";

        static JsonArray? StopTokenIds(string requestBody) => JsonNode.Parse(requestBody)!["stop_token_ids"] as JsonArray;

        [Theory]
        [InlineData("openai/gpt-oss-120b", true)]
        [InlineData("gpt-oss:20b", true)]
        [InlineData("GPT_OSS", true)]
        [InlineData("qwen3-coder", false)]
        [InlineData("local", false)]
        public async Task Gpt_oss_model_names_get_harmony_stop_tokens(string model, bool expected)
        {
            var handler = new FakeHttpHandler(Sse("{\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}"));
            using var client = new OpenAiChatClient(new LlmOptions { Model = model }, handler);

            await client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") } }, null, CancellationToken.None);

            var stop = StopTokenIds(handler.LastRequestBody!);
            Assert.Equal(expected, stop is not null);
            if (expected) Assert.Equal(new[] { 200002, 199999, 200012 }, stop!.Select(n => n!.GetValue<int>()));
        }

        [Fact]
        public async Task Harmony_stop_tokens_can_be_turned_off()
        {
            var handler = new FakeHttpHandler(Sse("{\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}"));
            using var client = new OpenAiChatClient(new LlmOptions { Model = "gpt-oss-20b", HarmonyStopTokens = false }, handler);

            await client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") } }, null, CancellationToken.None);

            Assert.Null(StopTokenIds(handler.LastRequestBody!));
        }

        [Fact]
        public async Task Harmony_parse_error_turns_on_stop_tokens_and_is_retried()
        {
            var handler = new SequenceHttpHandler(Sse(HarmonyErrorEvent), Sse("{\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}"));
            var options = new LlmOptions { Model = "served-name" };
            using var client = new OpenAiChatClient(options, handler);
            var request = new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") } };

            var ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(request, null, CancellationToken.None));
            Assert.True(ex.IsTransient);
            Assert.Contains("now sends stop_token_ids", ex.Message);
            Assert.True(options.HarmonyStopTokens);

            var response = await client.CompleteAsync(request, null, CancellationToken.None);

            Assert.Equal("ok", response.Content);
            Assert.Null(StopTokenIds(handler.RequestBodies[0]));
            Assert.Equal(3, StopTokenIds(handler.RequestBodies[1])!.Count);
        }

        [Fact]
        public async Task Harmony_parse_error_with_stop_tokens_names_the_server_fix()
        {
            var handler = new SequenceHttpHandler(Sse(HarmonyErrorEvent));
            using var client = new OpenAiChatClient(new LlmOptions { Model = "gpt-oss-120b" }, handler);

            var ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") } }, null, CancellationToken.None));

            Assert.StartsWith("LLM server error: Unexpected token 200012 while expecting start token 200006", ex.Message);
            Assert.Contains("generation_config.json", ex.Message);
        }

        [Fact]
        public async Task Request_contains_tools_options_and_extra_body()
        {
            var handler = new FakeHttpHandler(Sse("{\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}"));
            var options = new LlmOptions { Model = "m1", MaxOutputTokens = 100, ParallelToolCalls = true, ReasoningEffort = " Low", ExtraBody = new JsonObject { ["top_k"] = 20 } };
            using var client = new OpenAiChatClient(options, handler);

            await client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.System("sys"), ChatMessage.User("hi") }, Tools = new ToolDefinition[] { ReadTool } }, null, CancellationToken.None);

            var body = JsonNode.Parse(handler.LastRequestBody!)!;
            Assert.Equal("m1", body["model"]!.ToString());
            Assert.True(body["stream"]!.GetValue<bool>());
            Assert.True(body["stream_options"]!["include_usage"]!.GetValue<bool>());
            Assert.Equal(100, body["max_tokens"]!.GetValue<int>());
            Assert.Equal(20, body["top_k"]!.GetValue<int>());
            Assert.True(body["parallel_tool_calls"]!.GetValue<bool>());
            Assert.Equal("low", body["reasoning_effort"]!.ToString());
            Assert.Equal("read", body["tools"]![0]!["function"]!["name"]!.ToString());
            Assert.Null(body["tool_choice"]);
        }

        [Fact]
        public void Text_tool_calls_are_replayed_as_text_with_results_in_one_user_message()
        {
            var calls = new[] { new ToolCall("a", "read", "{}"), new ToolCall("b", "grep", "{}") };
            var messages = new List<ChatMessage>
            {
                ChatMessage.User("task"),
                ChatMessage.Assistant("", calls, textToolCalls: true, rawContent: "<tool_call>...</tool_call>"),
                ChatMessage.Tool("a", "read", "file text"),
                ChatMessage.Tool("b", "grep", "matches"),
                ChatMessage.User("next"),
            };

            var wire = OpenAiChatClient.SerializeMessages(messages, textMode: false, sendReasoning: false);

            Assert.Equal(3, wire.Count);
            Assert.Equal("<tool_call>...</tool_call>", wire[1]!["content"]!.ToString());
            Assert.Null(wire[1]!["tool_calls"]);
            var results = wire[2]!["content"]!.ToString();
            Assert.Equal("user", wire[2]!["role"]!.ToString());
            Assert.Contains("<tool_response name=\"read\">\nfile text\n</tool_response>", results);
            Assert.EndsWith("next", results);
        }

        [Fact]
        public void Native_tool_calls_are_replayed_with_tool_messages()
        {
            var messages = new List<ChatMessage>
            {
                ChatMessage.User("task"),
                ChatMessage.Assistant("checking", new ToolCall[] { new ToolCall("id1", "read", "{\"path\":\"a\"}") }),
                ChatMessage.Tool("id1", "read", "content"),
            };

            var wire = OpenAiChatClient.SerializeMessages(messages, textMode: false, sendReasoning: false);

            Assert.Equal("id1", wire[1]!["tool_calls"]![0]!["id"]!.ToString());
            Assert.Equal("tool", wire[2]!["role"]!.ToString());
            Assert.Equal("id1", wire[2]!["tool_call_id"]!.ToString());
        }
    }

    public class TextToolCallParserTests
    {
        static readonly string[] Names = new string[] { "read", "edit" };

        [Fact]
        public void Parses_qwen3_coder_xml_format()
        {
            var text = "<tool_call>\n<function=edit>\n<parameter=path>\na.cs\n</parameter>\n<parameter=old_string>\nint x = 1;\n</parameter>\n</function>\n</tool_call>";

            var (content, calls) = TextToolCallParser.Parse(text, Names);

            var call = Assert.Single(calls);
            Assert.Equal("edit", call.Name);
            var args = JsonNode.Parse(call.Arguments)!;
            Assert.Equal("a.cs", args["path"]!.ToString());
            Assert.Equal("int x = 1;", args["old_string"]!.ToString());
            Assert.Equal("", content);
        }

        [Fact]
        public void Parses_fenced_json_and_ignores_unknown_tools()
        {
            var (_, calls) = TextToolCallParser.Parse("```json\n{\"name\": \"read\", \"arguments\": {\"path\": \"b.cs\"}}\n```", Names);
            Assert.Single(calls);

            var (content, none) = TextToolCallParser.Parse("<tool_call>{\"name\": \"rm_rf\", \"arguments\": {}}</tool_call>", Names);
            Assert.Empty(none);
            Assert.Contains("rm_rf", content);
        }

        [Fact]
        public void Accepts_unclosed_block_and_string_arguments()
        {
            var (_, calls) = TextToolCallParser.Parse("<tool_call>{\"name\": \"read\", \"arguments\": \"{\\\"path\\\": \\\"c.cs\\\"}\"}", Names);

            var call = Assert.Single(calls);
            Assert.Equal("{\"path\": \"c.cs\"}", call.Arguments);
        }

        [Fact]
        public void Accepts_a_windows_path_whose_backslashes_are_not_escaped()
        {
            var (content, calls) = TextToolCallParser.Parse(@"<tool_call>{""name"": ""read"", ""arguments"": {""path"": ""src\Services\Order.cs""}}</tool_call>", Names);

            var call = Assert.Single(calls);
            Assert.Equal(@"src\Services\Order.cs", JsonNode.Parse(call.Arguments)!["path"]!.GetValue<string>());
            Assert.Equal("", content);
        }

        [Fact]
        public void Plain_prose_is_not_a_tool_call()
        {
            var (content, calls) = TextToolCallParser.Parse("The read tool shows that {braces} are balanced.", Names);
            Assert.Empty(calls);
            Assert.StartsWith("The read tool", content);
        }
    }

    public class ThinkFilterTests
    {
        [Fact]
        public void Holds_back_partial_tags()
        {
            var f = new ThinkFilter();
            var a = f.Push("Hello <");
            var b = f.Push("think>secret</think> world");
            var c = f.Flush();

            Assert.Equal("Hello ", a.Visible);
            Assert.Equal(" world", b.Visible);
            Assert.Equal("secret", b.Reasoning);
            Assert.Equal("", c.Visible);
        }

        [Fact]
        public void Flushes_text_that_only_looked_like_a_tag()
        {
            var f = new ThinkFilter();
            var a = f.Push("a <th");
            var b = f.Flush();
            Assert.Equal("a ", a.Visible);
            Assert.Equal("<th", b.Visible);
        }
    }
}
