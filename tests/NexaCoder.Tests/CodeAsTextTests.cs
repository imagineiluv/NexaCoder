using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Code that the model cannot write as a JSON string is asked for as a block of text.</summary>
    public class CodeAsTextTests
    {
        // From a run with an 8B model, shorter: quotes with and without a backslash, so that it cannot be known what is meant.
        const string Broken = "{\"path\": \"src/OrderCsv.cs\", \"content\": \"class OrderCsv\\n{\\n    string A() => $\"{1},{2}\\n\";\\n    bool B(string s) => s.Contains(\\\"\\\"\\\"\");\\n}\"}";
        const string Code = "class OrderCsv\n{\n    string A() => \"a,\\r\\n\";\n    bool B(string s) => s.Contains(\"\\\"\");\n}\n";

        static CodingAgent Agent(TempRepo repo, ScriptedLlm llm, NexaConfig config) =>
            new(llm, StandardTools.Create(), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));

        static NexaConfig Config(string model)
        {
            var config = new NexaConfig();
            config.Llm.Model = model;
            config.Agent.SelfReview = false;
            return config;
        }

        static ChatResponse Call(string id, string name, string arguments) => new() { ToolCalls = new[] { new ToolCall(id, name, arguments) } };

        [Theory]
        [InlineData("qwen3-8b", 1)]
        [InlineData("qwen3-coder-480b", 2)]
        public async Task The_file_is_written_from_the_block(string model, int failures)
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm();
            for (int i = 0; i < failures; i++) llm.Then(Call("c" + i, "write", Broken));
            llm.ThenAnswer("Here it is:\n\n```csharp\n" + Code + "```\nIt quotes values.").ThenAnswer("Done.");
            var agent = Agent(repo, llm, Config(model));

            await agent.RunAsync("Add src/OrderCsv.cs", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(Code, repo.Read("src/OrderCsv.cs").Replace("\r\n", "\n"));
            var history = agent.Session.History;
            var asked = llm.Requests[failures];
            Assert.Empty(asked.Tools);
            Assert.EndsWith("do not call a tool now: answer with the complete content of src/OrderCsv.cs in one ``` block, written as it is in a file, without escapes. NexaCoder makes the call from it.", asked.Messages.Last().Content);
            Assert.NotEmpty(llm.Requests[failures + 1].Tools);

            // The conversation has it as a call, with its quotes written as they have to be.
            var made = history.Where(m => m.ToolCalls is not null).Last();
            Assert.Equal("Here it is:", made.Content);
            Assert.Contains("s.Contains(\\\"\\\\\\\"\\\")", made.ToolCalls![0].Arguments);
            Assert.Equal(1, agent.Context.Stats[AgentStats.CallsCodeAsText]);
            Assert.Equal(failures, agent.Context.Stats[AgentStats.CallsBadJson]);
        }

        [Fact]
        public async Task An_answer_without_the_code_is_asked_for_once_more()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm().Then(Call("c1", "write", Broken)).ThenAnswer("I will write the file.").ThenAnswer("```\nclass OrderCsv { }\n```").ThenAnswer("Done.");
            var agent = Agent(repo, llm, Config("qwen3-8b"));

            await agent.RunAsync("Add src/OrderCsv.cs", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal("class OrderCsv { }\n", repo.Read("src/OrderCsv.cs").Replace("\r\n", "\n"));
            Assert.Contains("[note] Nothing was changed: the answer does not have the code as asked for. ", llm.Requests[2].Messages.Last().Content);
            Assert.Empty(llm.Requests[2].Tools);
        }

        [Fact]
        public async Task Nothing_is_asked_for_when_calls_are_not_to_be_fixed()
        {
            using var repo = new TempRepo();
            var config = Config("qwen3-8b");
            config.Agent.FixToolCalls = false;
            var llm = new ScriptedLlm().Then(Call("c1", "write", Broken)).ThenAnswer("It did not work.");
            var agent = Agent(repo, llm, config);

            await agent.RunAsync("Add src/OrderCsv.cs", NullAgentObserver.Instance, CancellationToken.None);

            Assert.NotEmpty(llm.Requests[1].Tools);
            Assert.Contains("are not valid JSON", llm.Requests[1].Messages.Last().Content);
        }

        [Theory]
        [InlineData("write", "{\"path\": \"a.cs\", \"content\": \"x\"y\"}", "```cs\nA\n```", "{\"path\":\"a.cs\",\"content\":\"A\\n\"}")]
        [InlineData("write", "{\"content\": \"x\"y\", \"path\": \"a.cs\"}", "```\nA", "{\"path\":\"a.cs\",\"content\":\"A\\n\"}")] // the end of the block was forgotten
        [InlineData("write", "{\"path\": \"a.cs\", \"content\": \"x\"y\"}", "```\nclass A { }\n```\nUse:\n```\nnew A();\n```", "{\"path\":\"a.cs\",\"content\":\"class A { }\\n\"}")]
        [InlineData("write", "{\"path\": \"a.md\", \"content\": \"x\"y\"}", "```\nRun:\n```\nb\n```\nEnd\n```", "{\"path\":\"a.md\",\"content\":\"Run:\\n```\\nb\\n```\\nEnd\\n\"}")]
        [InlineData("edit", "{\"path\": \"a.cs\", \"old_string\": \"x\"y\"}", "Old:\n```\n    A\n```\nNew:\n```\n    B\n```", "{\"path\":\"a.cs\",\"old_string\":\"    A\",\"new_string\":\"    B\"}")]
        [InlineData("edit", "{\"path\": \"a.cs\", \"old_string\": \"x\"y\"}", "```\nB\n```", null)] // what does it replace?
        [InlineData("replace_symbol", "{\"path\": \"a.cs\", \"symbol\": \"A.B\", \"line\": 7, \"new_code\": \"x\"y\"}", "```\nB\n```", "{\"path\":\"a.cs\",\"symbol\":\"A.B\",\"line\":7,\"new_code\":\"B\"}")]
        [InlineData("write", "{\"path\": \"a.cs\", \"content\": \"x\"y\"}", "Nothing.", null)]
        public void The_call_is_made_from_the_blocks(string tool, string sent, string reply, string? expected) =>
            Assert.Equal(expected, CodeAsText.For(tool, sent)!.Read(reply, false)?.Arguments);

        [Theory]
        [InlineData("grep", "{\"path\": \"a.cs\", \"pattern\": \"x\"y\"}")] // no code
        [InlineData("write", "{\"content\": \"x\"y, \"path\": \"a.cs\", more\"}")] // may be a part of the code
        [InlineData("write", "{\"content\": \"x\"y\"}")]
        [InlineData("replace_symbol", "{\"path\": \"a.cs\", \"new_code\": \"x\"y\"}")]
        public void Without_the_file_there_is_nothing_to_ask_for(string tool, string sent) => Assert.Null(CodeAsText.For(tool, sent));

        [Fact]
        public void A_block_that_was_cut_off_is_not_taken()
        {
            var text = CodeAsText.For("write", "{\"path\": \"a.cs\", \"content\": \"x\"y\"}")!;
            Assert.Null(text.Read("```\nclass A\n{", isCutOff: true));
            Assert.Equal("class A { }\n", (string?)JsonNode.Parse(text.Read("```\nclass A { }\n```\nIt has", isCutOff: true)!.Arguments)!["content"]);
        }
    }
}
