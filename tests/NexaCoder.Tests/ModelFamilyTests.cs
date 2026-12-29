using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>DeepSeek V4.1 and GLM-5.3-Flash: what their makers recommend, and what their servers refuse or fail on. And the seed.</summary>
    public class ModelFamilyTests
    {
        const string DeepSeek = "deepseek-ai/DeepSeek-V4.1-Flash-1214";
        const string Glm = "glm-5-3-flash";
        const string Done = "data: {\"choices\":[{\"delta\":{\"content\":\"Done.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";

        static readonly ToolDefinition Read = new("read", "Read a file", new JsonObject { ["type"] = "object" });

        static JsonObject Body(LlmOptions options, ChatRequest? request = null)
        {
            using var client = new OpenAiChatClient(options);
            return client.BuildRequestBody(request ?? new ChatRequest { Messages = new[] { ChatMessage.User("hi") }, Tools = new[] { Read } }, stream: true);
        }

        static string? Template(JsonObject body, string name) => body["chat_template_kwargs"]?[name]?.ToJsonString();

        [Theory]
        [InlineData("deepseek-ai/DeepSeek-V4.1-Flash-1214", "DeepSeek-V4.1-Flash-1214", 1.0, 1.0)]
        [InlineData("deepseek 4.1-flash-1214", "DeepSeek-V4.1-Flash-1214", 1.0, 1.0)]
        [InlineData("deepseek-flash", "DeepSeek-V4.1-Flash-1214", 1.0, 1.0)]
        [InlineData("deepseek-v4.1-flash", "DeepSeek-V4.1", 1.0, 0.95)]
        [InlineData("nvidia/deepseek-v4_1-flash", "DeepSeek-V4.1", 1.0, 0.95)]
        [InlineData("deepseek-v4-pro", "DeepSeek-V4", 1.0, 1.0)]
        [InlineData("zai-org/GLM-5.3-Flash", "GLM-5.3-Flash", 1.0, 0.95)]
        [InlineData("glm-5-3-flash", "GLM-5.3-Flash", 1.0, 0.95)]
        public void The_new_models_get_what_their_makers_recommend(string model, string family, double temperature, double topP)
        {
            var options = new LlmOptions { Model = model };
            Assert.Equal(new Sampling(temperature, topP, null, null, family), options.EffectiveSampling());
            Assert.True(options.SendsAllReasoning);
            Assert.Equal(8192, options.ReservedOutputTokens); // they think
            Assert.Equal("full", ModelProfile.For(new NexaConfig { Llm = options }).Name);
            Assert.Equal(0.3, new LlmOptions { Model = model, Temperature = 0.3 }.EffectiveSampling().Temperature);
        }

        [Theory]
        [InlineData("deepseek-r1")]
        [InlineData("deepseek-v3.2")]
        [InlineData("deepseek-coder:33b")]
        [InlineData("DeepSeek-R1-Distill-Qwen-14B-Flash")]
        [InlineData("glm-4.5-flash")]
        [InlineData("glm-5.1")]
        [InlineData("qwen3-coder")]
        [InlineData("muse-spark-open")]
        [InlineData("codellama-34b")]
        public void Other_models_stay_as_they_were(string model)
        {
            var options = new LlmOptions { Model = model };
            Assert.False(options.SendsReasoning);
            var body = Body(options);
            Assert.Null(body["reasoning_effort"]);
            Assert.Null(body["chat_template_kwargs"]);
            Assert.Equal("false", Template(Body(options, new ChatRequest { ThinkLess = true }), "enable_thinking"));
        }

        [Fact]
        public void DeepSeek_gets_the_reasoning_of_every_reply_back()
        {
            var call = new[] { new ToolCall("id1", "read", "{}") };
            var messages = new[]
            {
                ChatMessage.User("first"),
                ChatMessage.Assistant("done", Array.Empty<ToolCall>(), "old thoughts"),
                ChatMessage.User("second"),
                ChatMessage.Assistant("", call, null), // written by another model
                ChatMessage.Tool("id1", "read", "content"),
            };

            var request = new ChatRequest { Messages = messages, Tools = new[] { Read } };
            var own = Body(new LlmOptions { Model = "deepseek-flash", BaseUrl = "https://api.deepseek.com" }, request)["messages"]!;
            Assert.Equal("old thoughts", own[1]!["reasoning_content"]!.ToString());
            Assert.Null(own[1]!["reasoning"]);
            Assert.Equal("", own[3]!["reasoning_content"]!.ToString());
            Assert.Null(own[0]!["reasoning_content"]);

            var vllm = Body(new LlmOptions { Model = DeepSeek }, request)["messages"]!;
            Assert.Equal("old thoughts", vllm[1]!["reasoning"]!.ToString());
            Assert.Null(Body(new LlmOptions { Model = DeepSeek, SendReasoning = false }, request)["messages"]![1]!["reasoning_content"]);
        }

        [Theory]
        [InlineData(null, "75")]
        [InlineData("high", "75")]
        [InlineData("low", "50")]
        [InlineData("max", "100")]
        [InlineData("60", "60")]
        [InlineData("none", "\"none\"")]
        public void DeepSeeks_effort_means_the_same_on_every_server(string? set, string sent)
        {
            Assert.Equal(sent, Body(new LlmOptions { Model = DeepSeek, ReasoningEffort = set })["reasoning_effort"]!.ToJsonString());
            Assert.Equal(set, Body(new LlmOptions { Model = "deepseek-flash", BaseUrl = "https://api.deepseek.com", ReasoningEffort = set })["reasoning_effort"]?.ToString());
        }

        [Fact]
        public void DeepSeeks_own_server_gets_only_what_it_takes()
        {
            var request = new ChatRequest { Tools = new[] { Read }, RequireTool = true, ThinkLess = true, JsonSchema = new JsonObject() };
            var own = Body(new LlmOptions { Model = "deepseek-flash", BaseUrl = "https://api.deepseek.com/v1", ReasoningEffort = "max" }, request);
            Assert.Equal("disabled", own["thinking"]!["type"]!.ToString());
            foreach (var field in new[] { "seed", "tool_choice", "response_format", "chat_template_kwargs", "reasoning_effort" }) Assert.Null(own[field]);

            var vllm = Body(new LlmOptions { Model = DeepSeek, ExtraBody = new JsonObject { ["chat_template_kwargs"] = new JsonObject { ["thinking"] = true } } }, request);
            Assert.Null(vllm["thinking"]);
            Assert.Null(vllm["reasoning_effort"]);
            Assert.Equal("{\"enable_thinking\":false}", vllm["chat_template_kwargs"]!.ToJsonString());
            Assert.Equal("required", vllm["tool_choice"]!.ToString());
            Assert.NotNull(vllm["response_format"]);
        }

        [Fact]
        public void Glm_is_never_told_not_to_think()
        {
            var body = Body(new LlmOptions { Model = Glm });
            Assert.Equal("{\"reasoning_effort\":\"high\",\"clear_thinking\":false}", body["chat_template_kwargs"]!.ToJsonString());
            Assert.Null(body["reasoning_effort"]);

            // On SGLang, enable_thinking false with tools would write on to the output limit.
            var less = Body(new LlmOptions { Model = Glm }, new ChatRequest { Tools = new[] { Read }, ThinkLess = true });
            Assert.Equal("\"low\"", Template(less, "reasoning_effort"));
            Assert.Null(Template(less, "enable_thinking"));

            var set = new LlmOptions { Model = Glm, ExtraBody = new JsonObject { ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false, ["clear_thinking"] = true, ["other"] = 1 } } };
            Assert.Equal("{\"clear_thinking\":true,\"other\":1,\"reasoning_effort\":\"high\"}", Body(set)["chat_template_kwargs"]!.ToJsonString());
            Assert.NotNull(set.ExtraBody["chat_template_kwargs"]!["enable_thinking"]); // the settings stay as they are

            string? Effort(string word) => Template(Body(new LlmOptions { Model = Glm, ReasoningEffort = word }), "reasoning_effort");
            Assert.Equal(new[] { "\"low\"", "\"high\"", "\"high\"", "\"max\"" }, new[] { "low", "medium", "high", "MAX" }.Select(Effort));
            Assert.Equal("true", Template(Body(new LlmOptions { Model = Glm, SendReasoning = false }), "clear_thinking"));

            var zai = Body(new LlmOptions { Model = Glm, BaseUrl = "https://api.z.ai/api/paas/v4" }, new ChatRequest { ThinkLess = true });
            Assert.Null(zai["chat_template_kwargs"]);
            Assert.Null(zai["seed"]);
            Assert.Equal("low", zai["reasoning_effort"]!.ToString());
            Assert.True(new LlmOptions { Model = Glm }.SeesImages);
            Assert.False(new LlmOptions { Model = DeepSeek }.SeesImages);
        }

        [Fact]
        public async Task An_effort_that_a_server_refuses_as_a_number_is_left_out()
        {
            var handler = new SequenceHttpHandler(
                (HttpStatusCode.BadRequest, "{\"message\":\"body.reasoning_effort: Input should be 'low', 'medium' or 'high'\"}"),
                (HttpStatusCode.OK, Done), (HttpStatusCode.OK, Done));
            using var client = new OpenAiChatClient(new LlmOptions { Model = DeepSeek }, handler);
            for (int i = 0; i < 2; i++) Assert.Equal("Done.", (await client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("hi") } }, null, CancellationToken.None)).Content);
            Assert.Equal(new[] { true, false, false }, handler.RequestBodies.Select(b => b.Contains("reasoning_effort")));
        }

        [Fact]
        public async Task A_reply_that_a_busy_server_broke_off_is_worth_another_try()
        {
            var handler = new SequenceHttpHandler("data: {\"choices\":[{\"delta\":{\"content\":\"I wi\"},\"finish_reason\":\"insufficient_system_resource\"}]}\n\ndata: [DONE]\n\n");
            using var client = new OpenAiChatClient(new LlmOptions { Model = DeepSeek }, handler);
            var ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("hi") } }, null, CancellationToken.None));
            Assert.True(ex.IsTransient);
            Assert.Contains("insufficient_system_resource", ex.Message);
        }

        // ---- calls that a server without the model's parser leaves in the text -------------------

        [Theory]
        [InlineData("<｜DSML｜ calls>", "</｜DSML｜ calls>", "｜DSML｜ ")]   // V4.1
        [InlineData("<｜DSML｜tool_calls>", "</｜DSML｜tool_calls>", "｜DSML｜")] // V4
        [InlineData("<|DSML|calls>", "</|DSML|calls>", "|DSML|")]
        public void DeepSeeks_calls_in_the_text_are_found(string open, string close, string tag)
        {
            var text = "Both now.\n\n" + open + "\n" +
                       $"<{tag}invoke name=\"grep\">\n<{tag}parameter name=\"pattern\" string=\"true\">if (a < b && c == \"x\") // <tool_call></{tag}parameter>\n" +
                       $"<{tag}parameter name=\"max\" string=\"false\">20</{tag}parameter>\n<{tag}parameter name=\"include\" string=\"false\">[\"*.cs\"]</{tag}parameter>\n</{tag}invoke>\n" +
                       $"<{tag}invoke name=\"todo_read\">\n\n</{tag}invoke>\n" + close + "<｜end▁of▁sentence｜>";
            var (rest, calls) = TextToolCallParser.Parse(text, new[] { "grep", "todo_read" });
            Assert.Equal("Both now.", rest);
            Assert.Equal(new[] { "grep", "todo_read" }, calls.Select(c => c.Name));
            var args = JsonNode.Parse(calls[0].Arguments)!;
            Assert.Equal("if (a < b && c == \"x\") // <tool_call>", (string?)args["pattern"]);
            Assert.Equal(20, (int)args["max"]!);
            Assert.Equal("*.cs", (string?)args["include"]![0]);
            Assert.Equal("{}", calls[1].Arguments);

            // At the end of the thoughts it counts too; a call of an unknown tool stays text.
            Assert.Equal(2, ReasoningRecovery.Calls("I look." + text.Replace("<｜end▁of▁sentence｜>", ""), new[] { "grep", "todo_read" }).Calls.Count);
            Assert.Empty(TextToolCallParser.Parse(text, new[] { "read" }).Calls);
        }

        [Fact]
        public void Glms_calls_in_the_text_are_found()
        {
            var text = "I look.<tool_call>read<arg_key>path</arg_key><arg_value>src/A.cs</arg_value><arg_key>limit</arg_key><arg_value>40</arg_value></tool_call><tool_call>todo_read</tool_call>";
            var (rest, calls) = TextToolCallParser.Parse(text, new[] { "read", "todo_read" });
            Assert.Equal("I look.", rest);
            Assert.Equal(new[] { "{\"path\":\"src/A.cs\",\"limit\":\"40\"}", "{}" }, calls.Select(c => c.Arguments));

            // As GLM-4.5 writes it, and an unknown tool.
            var lines = "<tool_call>read\n<arg_key>path</arg_key>\n<arg_value>a\n  b</arg_value>\n</tool_call>";
            Assert.Equal("a\n  b", (string?)JsonNode.Parse(TextToolCallParser.Parse(lines, new[] { "read" }).Calls.Single().Arguments)!["path"]);
            Assert.Empty(TextToolCallParser.Parse(lines, new[] { "write" }).Calls);
        }

        [Theory]
        [InlineData("<｜DSML｜ calls>\n<｜DSML｜ invoke name=\"write\">\n<｜DSML｜ parameter name=\"path\" string=\"true\">A.cs</｜DSML｜ parameter>\n<｜DSML｜ parameter name=\"content\" string=\"true\">class A {")]
        [InlineData("<tool_call>write<arg_key>path</arg_key><arg_value>A.cs</arg_value><arg_key>content</arg_key><arg_value>class A {")]
        public void A_call_cut_off_within_a_value_is_not_carried_out(string text)
        {
            var call = TextToolCallParser.Parse(text, new[] { "write" }).Calls.Single();
            Assert.True(LenientJson.IsUnfinished(call.Arguments), call.Arguments);
        }

        [Fact]
        public async Task A_server_that_writes_one_character_without_end_is_stopped()
        {
            var chunk = "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"" + new string('!', 200) + "\"}}]}\n\n";
            var handler = new SequenceHttpHandler("data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"I look.\"}}]}\n\n" + string.Concat(Enumerable.Repeat(chunk, 100)));
            using var client = new OpenAiChatClient(new LlmOptions { Model = Glm }, handler);
            var response = await client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("hi") } }, null, CancellationToken.None);
            Assert.Equal(RepeatedText.FinishReason, response.FinishReason);
            Assert.Equal("I look.", response.Reasoning);

            Assert.Null(RepeatedText.FirstCopyEnd(new System.Text.StringBuilder(new string('-', 1000))));
            Assert.Null(RepeatedText.FirstCopyEnd(new System.Text.StringBuilder(new string(' ', 5000))));
        }

        // ---- Meta: Muse Glimmer and Llama ---------------------------------------------------------

        [Theory]
        [InlineData("meta-models/Muse-Glimmer-1.5-30B", "Muse Glimmer", 1.0, 0.95, 64)]
        [InlineData("Muse-Glimmer-30B-6bit", "Muse Glimmer", 1.0, 0.95, 64)]
        [InlineData("muse_glimmer", "Muse Glimmer", 1.0, 0.95, 64)]
        [InlineData("meta-llama/Llama-3.3-70B-Instruct", "Llama", 0.6, 0.9, null)]
        [InlineData("llama3.1:8b", "Llama", 0.6, 0.9, null)]
        [InlineData("Llama-4-Scout-17B-16E-Instruct", "Llama", 0.6, 0.9, null)]
        public void Metas_models_get_what_Meta_recommends(string model, string family, double temperature, double topP, int? topK)
        {
            var options = new LlmOptions { Model = model };
            Assert.Equal(new Sampling(temperature, topP, topK, null, family), options.EffectiveSampling());
            Assert.Equal(family == "Muse Glimmer", options.SendsReasoning); // between the steps of a request
            Assert.False(options.SendsAllReasoning);
            Assert.Equal(family == "Muse Glimmer" ? 8192 : 4096, options.ReservedOutputTokens);
        }

        [Theory]
        [InlineData(null, "high")]
        [InlineData("low", "low")]
        [InlineData("Medium", "medium")]
        [InlineData("max", "xhigh")]   // 1.5 answers any other word with an error
        [InlineData("none", "low")]    // it always thinks
        [InlineData("75", "high")]
        public void Muse_Glimmer_gets_an_effort_it_knows_under_the_names_of_both_versions(string? set, string sent)
        {
            var options = new LlmOptions { Model = "Muse-Glimmer-1.5-30B", ReasoningEffort = set };
            var body = Body(options);
            Assert.Equal($"{{\"reasoning_effort\":\"{sent}\",\"reasoning_strength\":\"{sent}\"}}", body["chat_template_kwargs"]!.ToJsonString());
            Assert.Null(body["reasoning_effort"]);

            var less = Body(options, new ChatRequest { ThinkLess = true });
            Assert.Equal("{\"reasoning_effort\":\"low\",\"reasoning_strength\":\"low\"}", less["chat_template_kwargs"]!.ToJsonString());
        }

        [Fact]
        public void An_effort_in_the_extra_body_of_Muse_Glimmer_stays()
        {
            var options = new LlmOptions { Model = "Muse-Glimmer-30B", ExtraBody = new JsonObject { ["chat_template_kwargs"] = new JsonObject { ["reasoning_strength"] = "medium" } } };
            Assert.Equal("{\"reasoning_strength\":\"medium\",\"reasoning_effort\":\"medium\"}", Body(options)["chat_template_kwargs"]!.ToJsonString());
            using var client = new OpenAiChatClient(options);
            Assert.StartsWith("effort medium, reasoning is sent back with tool calls", client.DescribeThinking());
        }

        const string MuseCall =
            "<atem:function_calls>\n<atem:invoke name=\"read.read\">\n<atem:parameter name=\"path\">src/A.cs</atem:parameter>\n<atem:parameter name=\"limit\">40</atem:parameter>\n</atem:invoke>\n</atem:function_calls>";

        [Fact]
        public void Muse_Glimmers_calls_in_the_text_are_found()
        {
            var text = "I look.\n" + MuseCall + "\n<atem:function_calls>\n<atem:invoke name=\"functions.write\">\n<atem:parameter name=\"content\">if (a < b && c == \"x\")\n  <tool_call>\n</atem:parameter>\n</atem:invoke>\n</atem:function_calls>";
            var (rest, calls) = TextToolCallParser.Parse(text, new[] { "read", "write" });
            Assert.Equal("I look.", rest);
            Assert.Equal(new[] { "read", "write" }, calls.Select(c => c.Name));
            Assert.Equal("{\"path\":\"src/A.cs\",\"limit\":\"40\"}", calls[0].Arguments);
            Assert.Equal("if (a < b && c == \"x\")\n  <tool_call>\n", (string?)JsonNode.Parse(calls[1].Arguments)!["content"]);

            Assert.Empty(TextToolCallParser.Parse(text, new[] { "grep" }).Calls);
            Assert.Single(ReasoningRecovery.Calls("I look.\n" + MuseCall, new[] { "read" }).Calls);
            Assert.True(LenientJson.IsUnfinished(TextToolCallParser.Parse(MuseCall.Substring(0, MuseCall.IndexOf("A.cs", StringComparison.Ordinal)), new[] { "read" }).Calls.Single().Arguments));
        }

        [Theory]
        [InlineData("<|python_tag|>{\"name\": \"read\", \"parameters\": {\"path\": \"a.cs\"}}<|eom_id|>", 1)]
        [InlineData("<|python_tag|>{\"name\": \"read\", \"parameters\": {\"path\": \"a.cs\"}}; {\"name\": \"read\", \"parameters\": {\"path\": \"b.cs\"}}", 2)]
        [InlineData("{\"name\": \"read\", \"parameters\": {\"path\": \"a.cs\"}}", 1)]
        public void Llamas_calls_in_the_text_are_found(string text, int count)
        {
            var (rest, calls) = TextToolCallParser.Parse(text, new[] { "read" });
            Assert.Equal("", rest);
            Assert.Equal(count, calls.Count);
            Assert.Equal("a.cs", (string?)JsonNode.Parse(calls[0].Arguments)!["path"]);
            Assert.Equal(text, TextToolCallParser.Parse(text, new[] { "grep" }).Content);
        }

        [Theory]
        [InlineData("read.read", "read")]
        [InlineData("functions.read", "read")]
        [InlineData("read.", "read")]
        [InlineData("read.file", "read.file")]
        [InlineData("read.reads", "read.reads")]
        public void A_name_written_twice_is_the_name(string written, string name) => Assert.Equal(name, NexaCoder.Core.Tools.ToolRegistry.CanonicalName(written));

        sealed class Shown : IStreamObserver
        {
            public System.Text.StringBuilder Text { get; } = new();
            public System.Text.StringBuilder Thoughts { get; } = new();
            public void OnTextDelta(string text) => Text.Append(text);
            public void OnReasoningDelta(string text) => Thoughts.Append(text);
        }

        /// <summary>The reply in pieces of some characters, as a server sends it that does not split it.</summary>
        static async Task<(ChatResponse Response, Shown Shown)> Stream(string text, int size, string model = "Muse-Glimmer-1.5-30B")
        {
            var chunks = Enumerable.Range(0, (text.Length + size - 1) / size).Select(i => text.Substring(i * size, Math.Min(size, text.Length - i * size)));
            var events = string.Concat(chunks.Select(c => "data: " + new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject { ["content"] = c } }) }.ToJsonString() + "\n\n"));
            using var client = new OpenAiChatClient(new LlmOptions { Model = model }, new SequenceHttpHandler(events + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n"));
            var shown = new Shown();
            return (await client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("hi") }, Tools = new[] { Read } }, shown, CancellationToken.None), shown);
        }

        public static IEnumerable<object[]> Sizes() => new[] { 1, 7, 1000 }.SelectMany(size => new[] { new object[] { size, true }, new object[] { size, false } });

        [Theory]
        [MemberData(nameof(Sizes))]
        public async Task The_channels_of_Muse_Glimmer_are_told_apart_when_the_server_does_not(int size, bool tokens)
        {
            // Most servers leave the special tokens out of the text.
            string Sent(string text) => tokens ? text : System.Text.RegularExpressions.Regex.Replace(text, @"<\|\w+\|>", "");
            var thought = string.Concat(Enumerable.Repeat("The assistant reads the file first. ", 10)).Trim();
            var self = " to=self<|message|>" + thought + "<|eom|>";

            var (answer, shown) = await Stream(Sent(self + "<|start|>assistant to=user<|message|>It is **done**: a < b.<|eot|>"), size);
            Assert.Equal("It is **done**: a < b.", answer.Content);
            Assert.Equal(thought, answer.Reasoning);
            Assert.Empty(answer.ToolCalls);
            Assert.Equal(answer.Content, shown.Text.ToString());
            Assert.Equal(thought, shown.Thoughts.ToString());

            var (call, seen) = await Stream(Sent(self + "<|start|>assistant to=user<|message|>I look.<|eom|><|start|>assistant to=read.read<|message|>" + MuseCall + "<|eot|>"), size);
            Assert.Equal("read", Assert.Single(call.ToolCalls).Name);
            Assert.Equal("I look.", call.Content);
            Assert.Equal(thought, call.Reasoning);
            Assert.Equal("I look.", seen.Text.ToString());
        }

        [Theory]
        [InlineData("Done. The assistant to=user part is a quote.")]
        [InlineData("to")]
        [InlineData("assistant")]
        [InlineData("to=selves is no channel? It starts like one.")]
        [InlineData("<|start|> is a token.")]
        public async Task An_answer_that_only_looks_like_a_channel_stays(string text)
        {
            foreach (var size in new[] { 1, 1000 })
            {
                var (response, shown) = await Stream(text, size);
                if (!text.StartsWith("to=", StringComparison.Ordinal)) Assert.Equal(text, response.Content);
                Assert.Equal(response.Content, shown.Text.ToString());
            }

            var other = " to=self<|message|>x<|eom|>";
            Assert.Equal(other.Trim(), (await Stream(other, 5, "qwen3-coder")).Response.Content);
        }

        // ---- keeping the reasoning costs room ----------------------------------------------------

        [Fact]
        public void Reasoning_that_goes_along_counts_and_is_the_first_text_to_go()
        {
            var config = new NexaConfig();
            config.Llm.ContextWindow = 16384;
            var session = new AgentSession();
            for (int i = 0; i < 12; i++)
            {
                session.History.Add(ChatMessage.User("question " + i));
                session.History.Add(ChatMessage.Assistant("answer " + i, Array.Empty<ToolCall>(), string.Concat(Enumerable.Repeat("some thought ", 500))));
            }

            int without = TokenEstimator.Estimate(session.History);
            foreach (var m in session.History) m.ReasoningStays = true;
            Assert.True(TokenEstimator.Estimate(session.History) > without + 12 * 1000);

            ContextPruner.Prune(session, config, 1000, NullAgentObserver.Instance);
            var replies = session.History.Where(m => m.Role == Roles.Assistant).ToList();
            Assert.Null(replies[0].Reasoning);
            Assert.NotNull(replies[replies.Count - 1].Reasoning);
            Assert.All(replies, m => Assert.StartsWith("answer ", m.Content));
        }

        // ---- seed --------------------------------------------------------------------------------

        [Fact]
        public async Task The_seed_is_42_and_the_next_one_for_the_same_request_again()
        {
            var handler = new SequenceHttpHandler(Done, Done, Done, Done);
            using var client = new OpenAiChatClient(new LlmOptions { Model = "m" }, handler);
            foreach (var question in new[] { "same", "same", "other", "same" })
            {
                await client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User(question) } }, null, CancellationToken.None);
            }

            Assert.Equal(new[] { 42, 43, 42, 44 }, handler.RequestBodies.Select(b => (int)JsonNode.Parse(b)!["seed"]!));
        }

        [Fact]
        public async Task A_seed_that_is_off_refused_or_unknown_to_the_server_is_not_sent()
        {
            Assert.Null(Body(new LlmOptions { Model = "m", Seed = null })["seed"]);
            Assert.Null(Body(new LlmOptions { Model = "gemini-3.8-pro", BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai" })["seed"]);
            Assert.Equal(7, (int)Body(new LlmOptions { Model = "m", ExtraBody = new JsonObject { ["seed"] = 7 } })["seed"]!);
            Assert.Equal(9, new LlmOptions { Model = "m", Seed = 9 }.With(new JsonObject { ["model"] = "other" }).Seed);
            Assert.Equal(new long?[] { 42, 44 }, new[] { 1, 3 }.Select(n => GoalAttempts.Vary(new LlmOptions(), n).Seed));
            Assert.Null(System.Text.Json.JsonSerializer.Deserialize<NexaConfig>("{ \"llm\": { \"seed\": null } }", NexaConfig.JsonOptions)!.Llm.Seed);

            var handler = new SequenceHttpHandler((HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"Unrecognized request argument supplied: seed\"}}"), (HttpStatusCode.OK, Done), (HttpStatusCode.OK, Done));
            using var client = new OpenAiChatClient(new LlmOptions { Model = "m" }, handler);
            for (int i = 0; i < 2; i++) await client.CompleteAsync(new ChatRequest { Messages = new[] { ChatMessage.User("hi") } }, null, CancellationToken.None);
            Assert.Equal(new[] { true, false, false }, handler.RequestBodies.Select(b => b.Contains("\"seed\"")));
        }
    }
}
