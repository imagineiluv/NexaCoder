using System;
using System.Linq;
using System.Text.Json.Nodes;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>/status says what every prompt starts with.</summary>
    public class PromptCostTests
    {
        static ToolDefinition Tool(string name, int chars) => new(name, new string('a', chars), new JsonObject());

        static string? ServerOf(string tool) => tool.StartsWith("plc_", StringComparison.Ordinal) ? "plc" : null;

        [Fact]
        public void Names_each_part_and_the_share_of_the_window()
        {
            var tools = new[] { Tool("read", 400), Tool("plc_tags", 1200), Tool("edit", 400) };
            var text = PromptCost.Describe(new string('r', 4000) + new string('i', 800), new string('i', 800), tools, ServerOf, new LlmOptions { ContextWindow = 32768 });

            Assert.StartsWith("Every prompt starts with ~", text);
            Assert.Contains(" of 32,768 tokens (5%): rules and facts about the project ~1,000, your instruction files ~201, 2 built-in tools ~", text);
            Assert.Contains(", 1 tool of MCP server plc ~", text);
            Assert.EndsWith(".", text);
            Assert.DoesNotContain("Less than half", text);
        }

        [Fact]
        public void Says_what_to_do_when_little_is_left()
        {
            var tools = new[] { Tool("read", 400), Tool("plc_tags", 9000) };
            var text = PromptCost.Describe(new string('r', 8000), "", tools, ServerOf, new LlmOptions { ContextWindow = 8192 });

            Assert.Contains("Less than half is left for the work. To get more: name only the tools you need under \"tools\" of the MCP server; raise llm.contextWindow, on the server too.", text);
            Assert.DoesNotContain("instruction files", text);
        }

        [Fact]
        public void Tools_written_into_the_prompt_are_not_counted_twice()
        {
            var tools = new[] { Tool("read", 4000) };
            var native = PromptCost.Describe("rules", "", tools, _ => null, new LlmOptions { ContextWindow = 32768, ToolMode = "native" });
            var system = "rules" + SystemPromptBuilder.TextToolInstructions(tools);
            var text = PromptCost.Describe(system, "", tools, _ => null, new LlmOptions { ContextWindow = 32768, ToolMode = "text" });

            int Total(string s) => int.Parse(s.Substring("Every prompt starts with ~".Length).Split(' ')[0].Replace(",", ""));
            Assert.InRange(Total(text) - Total(native), 0, 200);
        }

        [Fact]
        public void The_agent_describes_its_own_prompt()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            var agent = new CodingAgent(new ScriptedLlm(), StandardTools.Create(), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));

            var text = agent.DescribePromptCost();

            Assert.StartsWith("Every prompt starts with ~", text);
            Assert.Contains(" built-in tools ~", text);
            Assert.DoesNotContain("MCP server", text);
        }
    }
}
