using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Which tools are sent with a request, in which order.</summary>
    public class ToolRouterTests
    {
        [Fact]
        public void Tools_are_sent_group_by_group()
        {
            var tools = StandardTools.Create().Add(new TodoWriteTool(new AgentSession()));
            Assert.Equal(
                "read glob grep outline find_symbol todo_write find_references edit replace_symbol write build test run_command",
                string.Join(" ", tools.Definitions(AgentMode.Build).Select(t => t.Name)));
            Assert.All(tools.All, t => Assert.NotEqual(ToolGroups.Other, ToolGroups.Of(t)));
        }

        [Fact]
        public async Task A_tool_that_is_not_offered_can_still_be_called_in_text()
        {
            var chunk = new JsonObject
            {
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["delta"] = new JsonObject { ["content"] = "<tool_call>{\"name\":\"bash\",\"arguments\":{\"command\":\"dir\"}}</tool_call>" },
                }),
            };
            var body = "data: " + chunk.ToJsonString() + "\n\ndata: [DONE]\n\n";
            var offered = new[] { new ToolDefinition("read", "", new JsonObject()) };

            async Task<ChatResponse> Send(ChatRequest request)
            {
                using var client = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(body));
                return await client.CompleteAsync(request, null, CancellationToken.None);
            }

            Assert.Empty((await Send(new ChatRequest { Tools = offered })).ToolCalls);
            Assert.Equal("bash", Assert.Single((await Send(new ChatRequest { Tools = offered, KnownToolNames = StandardTools.Create().KnownNames })).ToolCalls).Name);
            Assert.Empty((await Send(new ChatRequest { KnownToolNames = StandardTools.Create().KnownNames })).ToolCalls); // no tools: a summary
        }

        [Fact]
        public void The_prompt_follows_the_tool_list_in_text_mode_only()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            var few = new[] { new ToolDefinition("read", "Reads.", new JsonObject()) };
            var more = new[] { few[0], new ToolDefinition("edit", "Edits.", new JsonObject()) };

            var native = new SystemPromptBuilder(repo.Root, config, "");
            Assert.Same(native.Build(AgentMode.Build, few), native.Build(AgentMode.Build, more));

            config.Llm.ToolMode = "text";
            var text = new SystemPromptBuilder(repo.Root, config, "");
            Assert.DoesNotContain("## edit", text.Build(AgentMode.Build, few));
            Assert.Contains("## edit", text.Build(AgentMode.Build, more));
            Assert.Same(text.Build(AgentMode.Build, few), text.Build(AgentMode.Build, few));
        }
    }
}
