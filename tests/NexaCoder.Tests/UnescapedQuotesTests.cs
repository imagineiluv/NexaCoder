using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Tool calls whose code holds quotes that the model did not escape.</summary>
    public class UnescapedQuotesTests
    {
        static JsonObject? Repair(string tool, string sent)
        {
            var call = ToolCallFixer.EscapeQuotes(new ToolCall("c1", tool, sent), StandardTools.Create());
            return call is null ? null : (JsonObject)JsonNode.Parse(call.Arguments)!;
        }

        [Fact]
        public void The_call_an_8b_model_sent_thirteen_times_is_read()
        {
            // As it was sent, with one bracket too many: refused every time, because the message is not escaped.
            const string Sent =
                @"{""path"": ""src/Shop/Inventory.cs"", ""old_string"": ""            _stock[product] = StockOf(product) - quantity;\n        }"", " +
                @"""new_string"": ""            if (currentStock < quantity)\n                throw new InvalidOperationException($""Cannot remove {quantity} from stock of {product}; only {currentStock} available."");\n" +
                @"            _stock[product] = currentStock - quantity;\n        }""}}";

            var args = Repair("edit", Sent)!;

            Assert.Equal(3, args.Count);
            Assert.Equal("src/Shop/Inventory.cs", args["path"]!.GetValue<string>());
            Assert.Equal("            _stock[product] = StockOf(product) - quantity;\n        }", args["old_string"]!.GetValue<string>());
            Assert.Equal(
                "            if (currentStock < quantity)\n                throw new InvalidOperationException($\"Cannot remove {quantity} from stock of {product}; only {currentStock} available.\");\n" +
                "            _stock[product] = currentStock - quantity;\n        }",
                args["new_string"]!.GetValue<string>());
        }

        [Theory]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""throw new E(""CLOSED"", $""Order {id} is {state}."");""}", "new_string", @"throw new E(""CLOSED"", $""Order {id} is {state}."");")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""F(""a"", ""b"")"",""new_string"":""y""}", "old_string", @"F(""a"", ""b"")")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""var s = new[] { ""a"" }""}", "new_string", @"var s = new[] { ""a"" }")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""Write(""}"");""}", "new_string", @"Write(""}"");")] // used to be read as Write(
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""return """"""}", "new_string", @"return """"")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""$""{n ?? ""none""}""""}", "new_string", @"$""{n ?? ""none""}""")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""Log(\""a\"", $""b {c}"");""}", "new_string", @"Log(""a"", $""b {c}"");")] // some escaped, some not
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""R(""\s+"")"",""replace_all"":true,}", "new_string", @"R(""\s+"")")]
        [InlineData("edit", @"{""file_path"":""a.cs"",""old_str"":""x"",""new_str"":""F(""a"")""}", "new_str", @"F(""a"")")] // names that are put right later
        [InlineData("write", @"{""path"":""a.json"",""content"":""{""a"": ""b"", ""c"": ""d""}""}", "content", @"{""a"": ""b"", ""c"": ""d""}")]
        [InlineData("run_command", @"{""command"":""dotnet test --filter ""Name~Order""""}", "command", @"dotnet test --filter ""Name~Order""")]
        // Only one of the two quotes is escaped, and no other one is on that line of code.
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""a.Text = \""읽는 중\"";\n  b.Text = $""새 주문 {n}건\"";\n}""}}", "new_string", "a.Text = \"읽는 중\";\n  b.Text = $\"새 주문 {n}건\";\n}")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""a.Text = $""합계 {n}원\"";"",""new_string"":""y""}", "old_string", "a.Text = $\"합계 {n}원\";")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""a.Text = \""읽는 중"";\nb();""}", "new_string", "a.Text = \"읽는 중\";\nb();")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""F($""a {n}\"", \""b\"");\nb();""}", "new_string", "F($\"a {n}\", \"b\");\nb();")]
        // A text that holds a quote, as CSV code has it: a call with one was sent 23 times and refused each time.
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""if (v.Contains(\"",\"") || v.Contains(""\""""))\n    F($""{a},{b}"");""}", "new_string", "if (v.Contains(\",\") || v.Contains(\"\\\"\"))\n    F($\"{a},{b}\");")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""v = v.Replace(""\"""", ""\""\"""");\nb();""}", "new_string", "v = v.Replace(\"\\\"\", \"\\\"\\\"\");\nb();")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""if (c == '\""') F(""a"");""}", "new_string", "if (c == '\"') F(\"a\");")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""if (c == '""' || d == '""') F(\""a\"");""}", "new_string", "if (c == '\"' || d == '\"') F(\"a\");")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""s == ""\""""}", "new_string", "s == \"\"")] // the last quote ends the argument
        public void Quotes_that_can_be_read_in_one_way_are_text(string tool, string sent, string name, string expected)
        {
            Assert.Equal(expected, Repair(tool, sent)![name]!.GetValue<string>());
        }

        [Theory]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""Write(""a\n"");""}")] // the line break of the code, or of JSON
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""s.Split('\n').Join("", "")""}")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""Say(""a \""b\"" c"");""}")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""P(""C:\\temp"");""}")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""s == """", ""new_string"":""t""}")] // one quote alone
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""5"" pipe"",""new_string"":""6"" pipe""}")]
        [InlineData("write", @"{""path"":""a.json"",""content"":""{""name"": ""b"", ""path"": ""d""}""}")] // its own path, or the one of the call
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""throw new E(""not finis")] // cut off
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""F(""a"")"" and more}")]
        [InlineData("edit", @"{""path"":""a.cs"",""path"":""b.cs"",""old_string"":""x"",""new_string"":""F(""a"")""}")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":}")] // not about quotes
        [InlineData("nothing", @"{""path"":""a""b""c""}")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""P(@""D:\Work\"");\nb();""}")] // the backslash is one of the path
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""F(\""a"", ""b\"");\nb();""}")]
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""F(""a\"""");\nb();""}")] // ends with an escaped quote
        [InlineData("edit", @"{""path"":""a.cs"",""old_string"":""x"",""new_string"":""P(@""\"""");\nb();""}")] // a backslash and the quote after it
        public void What_is_not_certain_is_refused(string tool, string sent)
        {
            Assert.Null(Repair(tool, sent));
            Assert.ThrowsAny<JsonException>(() => CodingAgent.ParseArguments(sent));
        }

        [Theory]
        [InlineData(@"{""path"":""a.cs"",""old_string"":""\""a\"""",""new_string"":""b""}")]
        [InlineData(@"{""path"":""src\Services\a.cs""}}")]
        [InlineData(@"{""path"":""a.cs""}{""path"":""a.cs""}")]
        [InlineData(@"{""path"":""a.cs""}""")]
        public void Arguments_that_can_be_read_already_stay_as_they_are(string sent)
        {
            Assert.Null(Repair("edit", sent));
            Assert.NotEmpty(CodingAgent.ParseArguments(sent));
        }

        [Fact]
        public async Task The_edit_runs_and_the_conversation_shows_the_call_escaped()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "old\n");
            var context = repo.Context();
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "a.txt" })
                .Then(new ChatResponse { ToolCalls = new[] { new ToolCall("1", "edit", @"{""path"":""a.txt"",""old_string"":""old"",""new_string"":""say(""hi"")""}}") } })
                .ThenAnswer("done");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, ""));

            await agent.RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal("say(\"hi\")\n", repo.Read("a.txt"));
            var history = llm.Requests[2].Messages;
            Assert.Equal(@"{""path"":""a.txt"",""old_string"":""old"",""new_string"":""say(\""hi\"")""}", history.Last(m => m.ToolCalls is not null).ToolCalls![0].Arguments);
            Assert.DoesNotContain("JSON", history.Last().Content); // it worked: the model would take a remark for a fault of its edit
            Assert.Equal(1, context.Stats[AgentStats.CallsQuotesFixed]);
            Assert.Equal(0, context.Stats[AgentStats.CallsBadJson]);
        }

        [Fact]
        public async Task Only_a_call_that_failed_says_that_quotes_were_not_escaped()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "old\n");
            var context = repo.Context();
            ToolCall Edit(string id, string from, string to) => new(id, "edit", $@"{{""path"":""a.txt"",""old_string"":""{from}"",""new_string"":""{to}""}}");
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "a.txt" })
                .Then(new ChatResponse { ToolCalls = new[] { Edit("1", "say(\"ho\")", "x") } })
                .Then(new ChatResponse { ToolCalls = new[] { Edit("2", "old", "say(\"hi\")") } })
                .Then(new ChatResponse { ToolCalls = new[] { Edit("3", "say(\"hi\")", "say(\"hi\")") } })
                .Then(new ChatResponse { ToolCalls = new[] { Edit("4", "say(\"hi\")", "say(\"hi\")") } })
                .ThenAnswer("done");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, ""));

            await agent.RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);

            var results = llm.Requests[5].Messages.Where(m => m.Role == Roles.Tool).Select(m => m.Content!).ToList();
            Assert.EndsWith(@"Write a quote inside a JSON string as \"".", results[1]);
            Assert.All(results.Skip(2), r => Assert.DoesNotContain("JSON", r));
            Assert.All(results.Skip(3), r => Assert.Contains(CodingAgent.EditIsIn, r));
            Assert.DoesNotContain("copy old_string", results[4]); // nothing failed, so there is no other way to try
        }

        [Fact]
        public async Task A_call_written_as_text_runs_too()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "old\n");
            var context = repo.Context();
            var (content, calls) = TextToolCallParser.Parse(
                "I change it.\n<tool_call>\n" + @"{""name"": ""write"", ""arguments"": {""path"": ""b.txt"", ""content"": ""say(""hi"")""}}" + "\n</tool_call>",
                new[] { "read", "write" });
            var llm = new ScriptedLlm()
                .Then(new ChatResponse { Content = content, ToolCalls = calls, ToolCallsFromText = true, RawContent = "raw" })
                .ThenAnswer("done");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, ""));

            await agent.RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal("I change it.", content);
            Assert.Equal("say(\"hi\")", repo.Read("b.txt").TrimEnd());
            Assert.Equal(1, context.Stats[AgentStats.CallsQuotesFixed]);
        }

        [Theory]
        [InlineData(@"<tool_call>{""name"": ""write"", ""arguments"": {""path"": ""b.txt"", ""content"": ""a\n(""b\n"")""}}</tool_call>", 1)] // not certain: the model is told
        [InlineData(@"<tool_call>{""name"": ""write"", ""arguments"": {""path"": ""b.txt"", ""content"": ""say(""h", 0)] // cut off
        [InlineData(@"<tool_call>{""name"": ""other"", ""arguments"": {""path"": ""b.txt"", ""content"": ""say(""hi"")""}}</tool_call>", 0)]
        [InlineData(@"<tool_call>{""name"": ""write"", and more}</tool_call>", 0)]
        public void A_complete_block_with_broken_arguments_is_a_call(string text, int expected)
        {
            var (content, calls) = TextToolCallParser.Parse(text, new[] { "read", "write" });

            Assert.Equal(expected, calls.Count);
            Assert.Equal(expected == 0 ? text : "", content);
        }

        [Fact]
        public async Task Quotes_are_left_alone_when_calls_are_not_to_be_fixed()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "old\n");
            var context = repo.Context();
            context.Config.Agent.FixToolCalls = false;
            var llm = new ScriptedLlm()
                .Then(new ChatResponse { ToolCalls = new[] { new ToolCall("1", "edit", @"{""path"":""a.txt"",""old_string"":""old"",""new_string"":""say(""hi"")""}") } })
                .ThenAnswer("done");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, ""));

            await agent.RunAsync("go", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal("old\n", repo.Read("a.txt"));
            Assert.Contains(@"write a quote as \"", a backslash as \\ and a line break as \n.", llm.Requests[1].Messages.Last().Content);
        }

        [Theory]
        [InlineData(@"{""path"": ""a.cs""}", @"{""path"": ""a.cs""}")]
        [InlineData(@"{""pattern"":""class\s""}", @"{""pattern"":""class\\s""}")]
        [InlineData(@"""{\""path\"":\""가.cs\""}""", @"{""path"":""가.cs""}")]
        [InlineData(@"{""path"":""a", @"{""invalid_json"":""{\""path\"":\""a""}")]
        public void Earlier_calls_go_back_to_the_server_as_valid_json(string sent, string expected)
        {
            var messages = new List<ChatMessage>
            {
                ChatMessage.User("task"),
                ChatMessage.Assistant("", new[] { new ToolCall("1", "read", sent) }),
                ChatMessage.Tool("1", "read", "result"),
            };

            var wire = OpenAiChatClient.SerializeMessages(messages, textMode: false, sendReasoning: false);

            Assert.Equal(expected, wire[1]!["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>());
        }
    }
}
