using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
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
        public void Existing_openai_client_constructor_signature_is_preserved()
        {
            Assert.NotNull(typeof(OpenAiChatClient).GetConstructor(new[] { typeof(LlmOptions), typeof(System.Net.Http.HttpMessageHandler) }));
        }
        [Fact]
        public async Task Keepalive_comments_do_not_keep_a_response_without_progress_alive()
        {
            using var client = new OpenAiChatClient(new LlmOptions { IdleTimeoutSeconds = 5 }, new CommentHandler()) { KeepAliveSpans = 1 };
            var ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(
                new ChatRequest { Messages = new[] { ChatMessage.User("hello") } }, new Recorder(), CancellationToken.None));
            Assert.Contains("progress", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task A_long_prompt_is_waited_for_while_the_server_shows_that_it_works()
        {
            await Patience.Turn();
            // The first text comes after 7 s, later than the 5 s without a sign of life.
            using var client = new OpenAiChatClient(new LlmOptions { IdleTimeoutSeconds = 5 }, new CommentHandler(answers: true));
            var response = await client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("long") } }, new Recorder(), CancellationToken.None);
            Assert.Equal("complete", response.Content);
        }

        [Fact]
        public async Task Partial_text_EOF_without_a_terminal_is_not_success_and_worth_another_try()
        {
            var body = "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n";
            var observer = new Recorder();
            using var client = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(body));
            var ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(
                new ChatRequest { Messages = new[] { ChatMessage.User("hello") } }, observer, CancellationToken.None));
            Assert.True(ex.IsTransient);
            Assert.True(ex.PartialResponse);
            Assert.Equal("partial", observer.Text);
        }

        [Fact]
        public async Task Partial_tool_EOF_without_a_terminal_is_not_released_for_execution()
        {
            var body = "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"read\",\"arguments\":\"{}\"}}]}}]}\n\n";
            using var client = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(body));
            var ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(
                new ChatRequest { Messages = new[] { ChatMessage.User("hello") }, Tools = new[] { ReadTool } }, new Recorder(), CancellationToken.None));
            Assert.True(ex.PartialResponse);
        }

        [Fact]
        public async Task An_explicit_finish_reason_followed_by_EOF_without_usage_is_valid()
        {
            var body = "data: {\"choices\":[{\"delta\":{\"content\":\"complete\"},\"finish_reason\":\"stop\"}]}\n\n";
            using var client = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(body));
            var response = await client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("hello") } }, new Recorder(), CancellationToken.None);
            Assert.Equal("complete", response.Content);
            Assert.Equal("stop", response.FinishReason);
            Assert.Null(response.Usage);
        }


        [Fact]
        public async Task Substantive_reasoning_keeps_a_slow_response_alive()
        {
            await Patience.Turn();
            using var client = new OpenAiChatClient(new LlmOptions { IdleTimeoutSeconds = 5 }, new CommentHandler(withProgress: true));
            var observer = new Recorder();
            var result = await client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("slow") } }, observer, CancellationToken.None);
            Assert.Equal("complete", result.Content);
            Assert.Contains("reasoning progress", observer.Reasoning);
        }

        static readonly string[] Pieces = Enumerable.Range(0, 20).Select(i => $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"w{i} \"}}}}]}}\n\n").ToArray();
        static readonly string[] End = { "data: {\"choices\":[{\"delta\":{\"content\":\"end\"},\"finish_reason\":\"stop\"}]}\n\n" };

        /// <summary>The server had finished the reply after 150 s, and NexaCoder waited another five minutes for the rest of it.</summary>
        [Fact]
        public async Task A_reply_that_stops_in_the_middle_is_given_up_soon()
        {
            using var client = new OpenAiChatClient(new LlmOptions { IdleTimeoutSeconds = 300 }, new SilentHandler(Pieces, silence: 60_000, End)) { LostAfter = TimeSpan.FromSeconds(1) };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("hello") } }, new Recorder(), CancellationToken.None));
            Assert.Contains("stopped arriving in the middle: nothing came for 1s", ex.Message);
            Assert.True(ex.PartialResponse);
            Assert.True(ex.IsTransient);
            Assert.InRange(watch.Elapsed.TotalSeconds, 0.9, 30);
        }

        [Theory]
        [InlineData("tools")] // a tool call may be held back by the server until it is whole
        [InlineData("few")] // it only began
        [InlineData("comment")] // the server says that it is still there
        public async Task A_pause_that_has_a_reason_is_waited_for(string why)
        {
            var before = why == "few" ? Pieces.Take(3).ToArray() : why == "comment" ? Pieces.Concat(new[] { ": keepalive\n\n" }).ToArray() : Pieces;
            using var client = new OpenAiChatClient(new LlmOptions { IdleTimeoutSeconds = 60 }, new SilentHandler(before, silence: 2500, End)) { LostAfter = TimeSpan.FromSeconds(1) };
            var request = new ChatRequest { Messages = new[] { ChatMessage.User("hello") }, Tools = why == "tools" ? new[] { ReadTool } : Array.Empty<ToolDefinition>() };
            var response = await client.CompleteAsync(request, new Recorder(), CancellationToken.None);
            Assert.EndsWith("end", response.Content);
        }

        /// <summary>Gives its lines at once, then nothing for a while, then the rest.</summary>
        sealed class SilentHandler : HttpMessageHandler
        {
            readonly string[] _before, _after;
            readonly int _silence;
            public SilentHandler(string[] before, int silence, string[] after) { _before = before; _silence = silence; _after = after; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SilentStream(this)) };
                response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return Task.FromResult(response);
            }

            sealed class SilentStream : MemoryStream
            {
                readonly SilentHandler _owner;
                readonly CancellationTokenSource _closed = new();
                int _at;
                public SilentStream(SilentHandler owner) => _owner = owner;

                public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
                {
                    int at = _at++;
                    if (at == _owner._before.Length)
                    {
                        try
                        {
                            await Task.Delay(_owner._silence, _closed.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            return 0; // as .NET Framework does at times when a response is closed during a read
                        }
                    }

                    var line = at < _owner._before.Length ? _owner._before[at] : at - _owner._before.Length < _owner._after.Length ? _owner._after[at - _owner._before.Length] : "";
                    var bytes = Encoding.UTF8.GetBytes(line);
                    Array.Copy(bytes, 0, buffer, offset, bytes.Length);
                    return bytes.Length;
                }

                protected override void Dispose(bool disposing) { _closed.Cancel(); base.Dispose(disposing); }
            }
        }

        [Fact]
        public async Task User_cancel_interrupts_a_comment_only_stream()
        {
            using var client = new OpenAiChatClient(new LlmOptions { IdleTimeoutSeconds = 5 }, new CommentHandler());
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CompleteAsync(
                new ChatRequest { Messages = new[] { ChatMessage.User("stop") } }, new Recorder(), cancel.Token));
        }

        sealed class CommentHandler : HttpMessageHandler
        {
            readonly bool _withProgress, _answers;
            public CommentHandler(bool withProgress = false, bool answers = false) { _withProgress = withProgress; _answers = answers || withProgress; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new CommentStream(_withProgress, _answers)) };
                response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return Task.FromResult(response);
            }
        }

        sealed class CommentStream : Stream
        {
            int _count;
            readonly bool _withProgress, _answers;
            public CommentStream(bool withProgress, bool answers) { _withProgress = withProgress; _answers = answers; }
            volatile bool _disposed;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override int Read(byte[] buffer,int offset,int count) => ReadAsync(buffer,offset,count,CancellationToken.None).GetAwaiter().GetResult();
            public override async Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken token)
            {
                await Task.Delay(250,token);
                if (_disposed) throw new ObjectDisposedException(nameof(CommentStream));
                if (++_count > 28) return 0;
                string line = _withProgress && _count == 12
                    ? "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"reasoning progress\"}}]}\n\n"
                    : _answers && _count == 28
                    ? "data: {\"choices\":[{\"delta\":{\"content\":\"complete\"},\"finish_reason\":\"stop\"}]}\n\n"
                    : ": keepalive\n\n";
                var bytes=Encoding.UTF8.GetBytes(line);
                Array.Copy(bytes,0,buffer,offset,bytes.Length);
                return bytes.Length;
            }
            protected override void Dispose(bool disposing) { _disposed = true; base.Dispose(disposing); }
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

        [Theory]
        [InlineData("https://generativelanguage.googleapis.com/v1beta/openai", "gemini-2.5-flash")]
        [InlineData("http://localhost:8000/v1", "models/gemini-2.5-flash")]
        public async Task Googles_model_names_lose_their_models_prefix(string baseUrl, string expected)
        {
            var json = "{\"object\":\"list\",\"data\":[{\"id\":\"models/gemini-2.5-flash\",\"object\":\"model\"},{\"id\":\"qwen3\"}]}";
            using var client = new OpenAiChatClient(new LlmOptions { BaseUrl = baseUrl }, new FakeHttpHandler(json, "application/json"));

            var models = await client.ListModelsAsync(CancellationToken.None);

            Assert.Equal(new[] { expected, "qwen3" }, models);
        }

        /// <summary>A small model wrote soft hyphens into long names: nothing is seen, and the copied name is found nowhere.</summary>
        [Fact]
        public async Task An_answer_has_no_soft_hyphens_and_a_call_keeps_its_own()
        {
            var body = Sse(
                "{\"choices\":[{\"delta\":{\"content\":\"`PLC\\u00ad\"}}]}",
                "{\"choices\":[{\"delta\":{\"content\":\"\\u00ad\"}}]}",
                "{\"choices\":[{\"delta\":{\"content\":\"V_Common`\",\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"function\":{\"name\":\"read\",\"arguments\":\"{\\\"path\\\":\\\"a\\u00adb.cs\\\"}\"}}]}}]}");
            using var client = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(body));
            var recorder = new Recorder();
            var request = new ChatRequest { Messages = new[] { ChatMessage.User("hi") }, Tools = new[] { ReadTool } };
            var response = await client.CompleteAsync(request, recorder, CancellationToken.None);
            Assert.Equal("`PLCV_Common`", response.Content);
            Assert.Equal("`PLCV_Common`", recorder.Text);
            Assert.Equal("a\u00ADb.cs", JsonNode.Parse(Assert.Single(response.ToolCalls).Arguments)!["path"]!.ToString());

            // A call written as text
            using var texts = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(Sse("{\"choices\":[{\"delta\":{\"content\":\"See Ord\\u00ader. <tool_call>{\\\"name\\\":\\\"read\\\",\\\"arguments\\\":{\\\"path\\\":\\\"a\\u00adb.cs\\\"}}</tool_call>\"}}]}")));
            response = await texts.CompleteAsync(request, null, CancellationToken.None);
            Assert.Equal("See Order.", response.Content);
            Assert.Equal("a\u00ADb.cs", JsonNode.Parse(Assert.Single(response.ToolCalls).Arguments)!["path"]!.ToString());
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
        public async Task A_tool_calls_other_fields_such_as_geminis_signature_go_back_unchanged()
        {
            var body = Sse(
                "{\"choices\":[{\"delta\":{\"role\":\"assistant\",\"tool_calls\":[{\"index\":0,\"id\":\"f1\",\"type\":\"function\",\"function\":{\"name\":\"read\",\"arguments\":\"{\\\"path\\\":\\\"a.cs\\\"}\"}," +
                "\"extra_content\":{\"google\":{\"thought_signature\":\"SIG-A\"}}},{\"index\":1,\"id\":\"f2\",\"type\":\"function\",\"function\":{\"name\":\"read\",\"arguments\":\"{\\\"path\\\":\\\"b.cs\\\"}\"}}]}}]}",
                "{\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}");
            using var client = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(body));

            var response = await client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") }, Tools = new ToolDefinition[] { ReadTool } }, null, CancellationToken.None);
            var wire = OpenAiChatClient.SerializeMessages(
                new List<ChatMessage> { ChatMessage.User("hi"), ChatMessage.Assistant("", response.ToolCalls), ChatMessage.Tool("f1", "read", "A"), ChatMessage.Tool("f2", "read", "B") },
                textMode: false, sendReasoning: false);

            Assert.Equal("SIG-A", (string?)response.ToolCalls[0].Extra!["extra_content"]!["google"]!["thought_signature"]);
            Assert.Null(response.ToolCalls[1].Extra);
            var calls = wire[1]!["tool_calls"]!.AsArray();
            Assert.Equal("{\"google\":{\"thought_signature\":\"SIG-A\"}}", calls[0]!["extra_content"]!.ToJsonString());
            Assert.Equal("f1", calls[0]!["id"]!.ToString());
            Assert.Null(calls[1]!["extra_content"]);
            Assert.Null(calls[0]!["index"]);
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

        static async Task<JsonNode> SentBody(LlmOptions options)
        {
            var handler = new FakeHttpHandler(Sse("{\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}"));
            using var client = new OpenAiChatClient(options, handler);
            await client.CompleteAsync(new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") } }, null, CancellationToken.None);
            return JsonNode.Parse(handler.LastRequestBody!)!;
        }

        [Theory]
        [InlineData("Qwen/Qwen3-Coder-30B-A3B-Instruct", 0.7, 0.8, 20, 1.05)]
        [InlineData("qwen3-coder:30b", 0.7, 0.8, 20, 1.05)]
        [InlineData("Qwen3-32B", 0.6, 0.95, 20, null)]
        [InlineData("Qwen3-30B-A3B-Instruct-2507", 0.7, 0.8, 20, null)]
        [InlineData("openai/gpt-oss-120b", 1.0, 1.0, null, null)]
        [InlineData("local", 0.2, null, null, null)]
        public async Task Sampling_follows_the_models_recommended_values(string model, double temperature, double? topP, int? topK, double? penalty)
        {
            var body = await SentBody(new LlmOptions { Model = model });

            Assert.Equal(temperature, body["temperature"]!.GetValue<double>());
            Assert.Equal(topP, body["top_p"]?.GetValue<double>());
            Assert.Equal(topK, body["top_k"]?.GetValue<int>());
            Assert.Equal(penalty, body["repetition_penalty"]?.GetValue<double>());
        }

        [Fact]
        public async Task Sampling_values_from_the_settings_win_and_null_leaves_them_out()
        {
            var body = await SentBody(new LlmOptions { Model = "qwen3-coder", Temperature = 0.3, TopK = null });

            Assert.Equal(0.3, body["temperature"]!.GetValue<double>());
            Assert.Equal(0.8, body["top_p"]!.GetValue<double>());
            Assert.Null(body["top_k"]);

            var gemini = await SentBody(new LlmOptions { Model = "gemini-3.8-flash" });
            Assert.Null(gemini["temperature"]);
        }

        [Fact]
        public async Task Googles_endpoint_gets_only_openai_sampling_fields()
        {
            var body = await SentBody(new LlmOptions { BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai", Model = "gemma-4-26b-a4b-it" });

            Assert.Equal(0.95, body["top_p"]!.GetValue<double>());
            Assert.Null(body["top_k"]);
        }

        [Fact]
        public void Settings_tell_a_value_left_out_from_one_set_to_the_default()
        {
            using var repo = new TempRepo();
            var unset = NexaConfig.Load(repo.Root, repo.Write("a.json", "{ \"llm\": { \"model\": \"qwen3-coder\" } }"));
            var set = NexaConfig.Load(repo.Root, repo.Write("b.json", "{ \"llm\": { \"model\": \"qwen3-coder\", \"temperature\": 0.2, \"topP\": null } }"));

            Assert.Equal(0.7, unset.Llm.EffectiveSampling().Temperature);
            Assert.Equal("Qwen3-Coder", unset.Llm.EffectiveSampling().Family);
            Assert.Equal(0.2, set.Llm.EffectiveSampling().Temperature);
            Assert.Null(set.Llm.EffectiveSampling().TopP);
            Assert.Equal(20, set.Llm.EffectiveSampling().TopK);
            Assert.Equal(0.7, unset.Llm.Clone().EffectiveSampling().Temperature);
            Assert.Equal(0.2, set.Llm.Clone().EffectiveSampling().Temperature);
        }

        const string Loop = "But the test expects 13, which suggests that the stock was 10 before the order was paid, and 7 after it. ";

        [Theory]
        [InlineData("The code is right. ", Loop, 4, true)]
        [InlineData("The code is right. ", Loop, 3, false)] // too short to be sure
        [InlineData("", "Let me check the setup of the test again.\n\nActually, I think I found it.\n\n", 6, true)]
        [InlineData("", "-----------------------------------------", 40, false)]
        [InlineData("", "| 1 | 2 | 3 | 4 | 5 | 6 | 7 | 8 |\n", 40, false)]
        public void Repeated_text_is_found_word_for_word(string before, string part, int times, bool found)
        {
            var text = new System.Text.StringBuilder(before);
            for (int i = 0; i < times; i++) text.Append(part);

            Assert.Equal(found ? before.Length + part.Length : (int?)null, RepeatedText.FirstCopyEnd(text));
            Assert.Null(RepeatedText.FirstCopyEnd(text.Append("Now something else.")));
        }

        [Theory]
        [InlineData("{", "\n    \n  ", 9, true)]
        [InlineData("", " \n", 30, true)]
        [InlineData("{", "\n    \n  ", 5, false)] // two or three blank lines are no fault
        [InlineData("a |", "                    ", 9, false)]
        public void Blank_lines_without_an_end_are_found(string before, string part, int times, bool found)
        {
            var text = new System.Text.StringBuilder(before).Insert(before.Length, part, times);
            Assert.Equal(found ? before.Length : (int?)null, RepeatedText.BlankEnd(text));
            Assert.Null(RepeatedText.BlankEnd(text.Append("}")));
        }

        [Fact]
        public async Task A_reply_of_blank_lines_is_ended()
        {
            const string blank = "data: {\"choices\":[{\"delta\":{\"content\":\"\\n    \\n  \"}}]}\n\n";
            var body = "data: {\"choices\":[{\"delta\":{\"content\":\"{\"}}]}\n\n" + string.Concat(Enumerable.Repeat(blank, 40)) + "data: {\"choices\":[{\"delta\":{\"content\":\"late\"}}]}\n\ndata: [DONE]\n\n";
            using var client = new OpenAiChatClient(new LlmOptions(), new SequenceHttpHandler((System.Net.HttpStatusCode.OK, body)));
            var response = await client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("go") } }, null, CancellationToken.None);
            Assert.Equal("{", response.Content);
            Assert.Equal(RepeatedText.FinishReason, response.FinishReason);
        }

        /// <summary>Four at a time, for each of them waits out a limit of five seconds or more.</summary>
        [Fact]
        public async Task A_stream_that_falls_silent_is_not_waited_for_longer_than_needed()
        {
            const string text = "data: {\"choices\":[{\"delta\":{\"content\":\"Done.\"},\"finish_reason\":null}]}\n\n";
            const string end = "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n";
            await Patience.Turn();
            var clock = System.Diagnostics.Stopwatch.StartNew();

            var complete = AskAsync(text + end, new LlmOptions()); // only the number of tokens and [DONE] are missing
            var begun = AskAsync(text, new LlmOptions { StreamPauseSeconds = 5 });
            var notBegun = AskAsync("data: {\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"\"}}]}\n\n", new LlmOptions { StreamPauseSeconds = 5, IdleTimeoutSeconds = 7 }); // it reads the prompt
            var asBefore = AskAsync(text, new LlmOptions { IdleTimeoutSeconds = 6 });

            Assert.Equal("Done.", (await complete).Content);
            Assert.Equal("stop", (await complete).FinishReason);
            Assert.Equal("The reply stopped arriving in the middle: nothing came for 5s after it had been flowing. The connection was probably lost on the way (llm.streamPauseSeconds).", (await Assert.ThrowsAsync<LlmException>(() => begun)).Message);
            Assert.Equal("No progress from the LLM server for 7s (llm.idleTimeoutSeconds).", (await Assert.ThrowsAsync<LlmException>(() => notBegun)).Message);
            Assert.Equal("No progress from the LLM server for 6s (llm.idleTimeoutSeconds).", (await Assert.ThrowsAsync<LlmException>(() => asBefore)).Message);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(25), clock.Elapsed.ToString());

            static async Task<ChatResponse> AskAsync(string sent, LlmOptions options)
            {
                using var client = new OpenAiChatClient(options, new OpenStreamHandler(sent));
                return await client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("go") } }, null, CancellationToken.None);
            }
        }

        /// <summary>Sends this much of an event stream, and then nothing more.</summary>
        sealed class OpenStreamHandler : System.Net.Http.HttpMessageHandler
        {
            readonly string _sent;

            public OpenStreamHandler(string sent) => _sent = sent;

            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var content = new System.Net.Http.StreamContent(new OpenStream(_sent));
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
            }
        }

        [Theory]
        // Blank lines: once more without the schema. An answer that is no JSON for another reason, or that comes back the same way: no answer.
        [InlineData("{", RepeatedText.FinishReason, "{\"wrong\": \"test\"}", "test", 2)]
        [InlineData("{\"wrong\": \"code\"}", "stop", "", "code", 1)]
        [InlineData("I think so.", "stop", "{\"wrong\": \"test\"}", null, 1)]
        [InlineData("{", RepeatedText.FinishReason, "{", null, 2)]
        public async Task A_question_that_ends_in_blank_lines_is_asked_once_more(string first, string finish, string second, string? expected, int asked)
        {
            var llm = new ScriptedLlm().Then(new ChatResponse { Content = first, FinishReason = finish }).Then(new ChatResponse { Content = second, FinishReason = second == "{" ? RepeatedText.FinishReason : "stop" });
            var schema = new JsonObject { ["type"] = "object" };
            var answer = await NexaCoder.Core.Agent.InternalQuery.AskAsync(llm, new NexaCoder.Core.Agent.AgentSession(), "Judge.", "Which?", schema, CancellationToken.None);

            Assert.Equal(expected, answer?["wrong"]?.ToString());
            Assert.Equal(asked, llm.Requests.Count);
            Assert.Same(schema, llm.Requests[0].JsonSchema);
            if (asked == 2) Assert.Null(llm.Requests[1].JsonSchema);
        }

        [Theory]
        [InlineData("content")]
        [InlineData("reasoning_content")]
        public async Task A_reply_that_repeats_itself_is_ended(string field)
        {
            // A server that would go on for ever: the client has to hang up.
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync();
                var stream = connection.GetStream();
                await stream.ReadAsync(new byte[65536], 0, 65536);
                async Task Send(string text)
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                    await stream.WriteAsync(bytes, 0, bytes.Length);
                }

                await Send("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\n\r\n");
                try
                {
                    for (int sent = 0; ; sent++)
                    {
                        var text = sent == 0 ? "The code is right. " : Loop.Substring((sent - 1) % 4 * (Loop.Length / 4), (sent - 1) % 4 == 3 ? Loop.Length - Loop.Length / 4 * 3 : Loop.Length / 4);
                        var line = "data: {\"choices\":[{\"delta\":{\"" + field + "\":\"" + text + "\"}}]}\n\n";
                        await Send(line.Length.ToString("x") + "\r\n" + line + "\r\n");
                        await Task.Delay(5);
                    }
                }
                catch (System.IO.IOException)
                {
                    return; // the client is gone
                }
            });

            try
            {
                using var client = new OpenAiChatClient(new LlmOptions { BaseUrl = $"http://127.0.0.1:{port}/v1" });
                var reply = client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("go") } }, null, CancellationToken.None);
                Assert.Same(reply, await Task.WhenAny(reply, Task.Delay(20000)));
                Assert.Same(server, await Task.WhenAny(server, Task.Delay(20000)));

                var response = await reply;
                Assert.Equal(RepeatedText.FinishReason, response.FinishReason);
                Assert.Equal(("The code is right. " + Loop).Trim(), (field == "content" ? response.Content : response.Reasoning)!.Trim());
                Assert.Equal(field == "content", response.Content.Length > 0);
            }
            finally
            {
                listener.Stop();
            }
        }

        [Fact]
        public async Task A_required_tool_is_named_only_when_it_is_offered()
        {
            const string ok = "data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\ndata: [DONE]\n\n";
            var handler = new SequenceHttpHandler((System.Net.HttpStatusCode.OK, ok), (System.Net.HttpStatusCode.OK, ok));
            using var client = new OpenAiChatClient(new LlmOptions(), handler);
            foreach (var name in new[] { "read", "edit" })
            {
                await client.CompleteAsync(new ChatRequest
                {
                    Messages = new[] { ChatMessage.User("go") },
                    Tools = new[] { new ToolDefinition("read", "", new JsonObject()) },
                    RequireTool = true,
                    RequiredToolName = name,
                }, null, CancellationToken.None);
            }

            Assert.Equal(
                new[] { "{\"type\":\"function\",\"function\":{\"name\":\"read\"}}", "\"required\"" },
                handler.RequestBodies.Select(b => JsonNode.Parse(b)!["tool_choice"]!.ToJsonString()));
        }

        [Fact]
        public async Task A_required_tool_call_is_dropped_when_the_server_refuses_it()
        {
            const string ok = "data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\ndata: [DONE]\n\n";
            var handler = new SequenceHttpHandler(
                (System.Net.HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"tool_choice required is not supported\"}}"),
                (System.Net.HttpStatusCode.OK, ok),
                (System.Net.HttpStatusCode.OK, ok));
            using var client = new OpenAiChatClient(new LlmOptions(), handler);
            var request = new ChatRequest
            {
                Messages = new[] { ChatMessage.User("go") },
                Tools = new[] { new ToolDefinition("read", "", new JsonObject()) },
                RequireTool = true,
            };

            Assert.Equal("hi", (await client.CompleteAsync(request, null, CancellationToken.None)).Content);
            await client.CompleteAsync(request, null, CancellationToken.None);

            Assert.Equal(new[] { "required", null, null }, handler.RequestBodies.Select(b => (string?)JsonNode.Parse(b)!["tool_choice"]));
        }

        [Fact]
        public async Task Cached_prompt_tokens_are_read_when_the_server_gives_them()
        {
            const string body = "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":5,\"prompt_tokens_details\":{\"cached_tokens\":64}}}\n\n" +
                "data: [DONE]\n\n";
            using var client = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(body));
            var response = await client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("go") } }, null, CancellationToken.None);
            Assert.Equal(new TokenUsage(100, 5, 64), response.Usage);
        }

        [Theory]
        [InlineData("qwen3-8b", null, null, false)]
        [InlineData("qwen3-8b", "high", "low", false)]
        [InlineData("gpt-oss-20b", null, "low", null)]
        [InlineData("gemini-3-flash", "minimal", "minimal", false)]
        public void Thinking_is_turned_off_or_down_when_asked(string model, string? effort, string? sentEffort, bool? sentThinking)
        {
            var options = new LlmOptions { Model = model, ReasoningEffort = effort, ExtraBody = new JsonObject { ["chat_template_kwargs"] = new JsonObject { ["x"] = 1 } } };
            using var client = new OpenAiChatClient(options);

            var body = client.BuildRequestBody(new ChatRequest { ThinkLess = true }, stream: true);
            var normal = client.BuildRequestBody(new ChatRequest(), stream: true);

            Assert.Equal(sentEffort, (string?)body["reasoning_effort"]);
            Assert.Equal(sentThinking, (bool?)body["chat_template_kwargs"]!["enable_thinking"]);
            Assert.Equal(1, (int)body["chat_template_kwargs"]!["x"]!);
            Assert.Equal(effort, (string?)normal["reasoning_effort"]);
            Assert.Null(normal["chat_template_kwargs"]!["enable_thinking"]);
        }

        [Fact]
        public async Task A_server_that_refuses_less_thinking_is_asked_again_without_it()
        {
            const string ok = "data: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\ndata: [DONE]\n\n";
            var handler = new SequenceHttpHandler(
                (System.Net.HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"Extra inputs are not permitted: chat_template_kwargs\"}}"),
                (System.Net.HttpStatusCode.OK, ok),
                (System.Net.HttpStatusCode.OK, ok));
            using var client = new OpenAiChatClient(new LlmOptions(), handler);
            var request = new ChatRequest { Messages = new[] { ChatMessage.User("go") }, ThinkLess = true };

            Assert.Equal("hi", (await client.CompleteAsync(request, null, CancellationToken.None)).Content);
            await client.CompleteAsync(request, null, CancellationToken.None);

            Assert.Equal(new[] { true, false, false }, handler.RequestBodies.Select(b => b.Contains("enable_thinking")));
        }

        [Fact]
        public async Task A_server_that_refuses_a_json_schema_is_asked_again_without_it()
        {
            const string ok = "data: {\"choices\":[{\"delta\":{\"content\":\"{}\"}}]}\n\ndata: [DONE]\n\n";
            var handler = new SequenceHttpHandler(
                (System.Net.HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"response_format is not supported\"}}"),
                (System.Net.HttpStatusCode.OK, ok),
                (System.Net.HttpStatusCode.OK, ok));
            using var client = new OpenAiChatClient(new LlmOptions(), handler);
            var request = new ChatRequest { Messages = new[] { ChatMessage.User("go") }, JsonSchema = new System.Text.Json.Nodes.JsonObject { ["type"] = "object" } };
            await client.CompleteAsync(request, null, CancellationToken.None);
            await client.CompleteAsync(request, null, CancellationToken.None);

            Assert.Contains("\"response_format\":{\"type\":\"json_schema\",\"json_schema\":{\"name\":\"answer\",\"strict\":true,\"schema\":{\"type\":\"object\"}}}", handler.RequestBodies[0]);
            Assert.Equal(new[] { true, false, false }, handler.RequestBodies.Select(b => b.Contains("response_format")));
        }

        [Fact]
        public async Task A_server_that_refuses_top_k_is_asked_again_without_it()
        {
            var handler = new SequenceHttpHandler(
                (System.Net.HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"Unrecognized request argument supplied: top_k\"}}"),
                (System.Net.HttpStatusCode.OK, Sse("{\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}")),
                (System.Net.HttpStatusCode.OK, Sse("{\"choices\":[{\"delta\":{\"content\":\"again\"}}]}")));
            using var client = new OpenAiChatClient(new LlmOptions { Model = "qwen3-coder" }, handler);
            var request = new ChatRequest { Messages = new ChatMessage[] { ChatMessage.User("hi") } };

            Assert.Equal("ok", (await client.CompleteAsync(request, null, CancellationToken.None)).Content);
            Assert.Equal("again", (await client.CompleteAsync(request, null, CancellationToken.None)).Content);

            Assert.NotNull(JsonNode.Parse(handler.RequestBodies[0])!["top_k"]);
            Assert.Null(JsonNode.Parse(handler.RequestBodies[1])!["top_k"]);
            Assert.Null(JsonNode.Parse(handler.RequestBodies[2])!["repetition_penalty"]);
            Assert.Equal(0.8, JsonNode.Parse(handler.RequestBodies[2])!["top_p"]!.GetValue<double>());
        }

        [Fact]
        public void Reasoning_goes_back_only_for_the_steps_since_the_last_user_message()
        {
            var call = new ToolCall[] { new ToolCall("id1", "read", "{\"path\":\"a\"}") };
            var messages = new List<ChatMessage>
            {
                ChatMessage.User("first"),
                ChatMessage.Assistant("done", Array.Empty<ToolCall>(), "old thoughts"),
                ChatMessage.User("second"),
                ChatMessage.Assistant("", call, "new thoughts"),
                ChatMessage.Tool("id1", "read", "content"),
            };

            var wire = OpenAiChatClient.SerializeMessages(messages, textMode: false, sendReasoning: true);
            var off = OpenAiChatClient.SerializeMessages(messages, textMode: false, sendReasoning: false);

            Assert.Null(wire[1]!["reasoning_content"]);
            Assert.Equal("new thoughts", wire[3]!["reasoning_content"]!.ToString());
            Assert.Equal("new thoughts", wire[3]!["reasoning"]!.ToString());
            Assert.Null(off[3]!["reasoning_content"]);
            Assert.True(new LlmOptions { Model = "gpt-oss-20b" }.SendsReasoning);
            Assert.False(new LlmOptions { Model = "gpt-oss-20b", SendReasoning = false }.SendsReasoning);
            Assert.False(new LlmOptions { Model = "qwen3-coder" }.SendsReasoning);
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
