using System.Linq;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>What a model gets by its size: rules, tools and room for the reply.</summary>
    public class ModelProfileTests
    {
        [Theory]
        [InlineData("qwen3-8b", "auto", "small")]
        [InlineData("Qwen/Qwen2.5-Coder-14B-Instruct-AWQ", "auto", "small")]
        [InlineData("qwen2.5-coder:7b-instruct-q4_K_M", "auto", "small")]
        [InlineData("gemma-3n-e4b-it", "auto", "small")]
        [InlineData("gpt-oss-20b", "auto", "full")]
        [InlineData("Qwen3-Coder-30B-A3B-Instruct", "auto", "full")]
        [InlineData("mixtral-8x7b", "auto", "full")]
        [InlineData("some-model-4bit", "auto", "full")]
        [InlineData("local", "auto", "full")]
        [InlineData("local", " Small ", "small")]
        [InlineData("qwen3-8b", "full", "full")]
        public void The_profile_follows_the_size_in_the_name_unless_set(string model, string setting, string expected)
        {
            var config = new NexaConfig();
            config.Llm.Model = model;
            config.Agent.Profile = setting;
            Assert.Equal(expected, ModelProfile.For(config).Name);
        }

        [Fact]
        public void The_small_profile_has_short_rules_and_an_example()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            var full = new SystemPromptBuilder(repo.Root, config, "the project").Build(AgentMode.Plan, new ToolDefinition[0]);
            config.Agent.Profile = "small";
            var small = new SystemPromptBuilder(repo.Root, config, "the project").Build(AgentMode.Plan, new ToolDefinition[0]);

            Assert.DoesNotContain("# Example", full);
            Assert.Contains("# Example", small);
            Assert.Contains("# Mode: PLAN", small);
            Assert.EndsWith("the project", small);
            Assert.True(TokenEstimator.Estimate(small) < TokenEstimator.Estimate(full));
        }

        [Fact]
        public void A_small_model_gets_a_smaller_context_and_can_have_the_router_alone()
        {
            var config = new NexaConfig();
            Assert.Equal(0.8, ModelProfile.For(config).PruneThreshold);
            config.Agent.Router.Enabled = config.Agent.Router.SmallModelsOnly = true;
            Assert.False(RouterOptions.IsOn(config));
            config.Llm.Model = "qwen3-8b";
            Assert.True(RouterOptions.IsOn(config));
            Assert.Equal(0.5, ModelProfile.For(config).PruneThreshold);
            config.Agent.Router.Enabled = false;
            Assert.False(RouterOptions.IsOn(config));
        }

        [Fact]
        public void Hidden_tools_are_not_offered_but_still_work()
        {
            var tools = StandardTools.Create().Hide(ModelProfile.Small.WithoutTools);

            Assert.DoesNotContain(tools.ForMode(AgentMode.Build), t => t.Name == "outline");
            Assert.DoesNotContain(tools.ForMode(AgentMode.Plan), t => t.Name is "outline" or "edit");
            Assert.Contains(tools.ForMode(AgentMode.Build), t => t.Name == "edit");
            Assert.Equal("outline", tools.Find("outline")!.Name);
        }

        [Fact]
        public void Models_that_think_get_more_room_unless_it_is_set_or_the_window_is_small()
        {
            Assert.Equal(4096, new LlmOptions { Model = "qwen3-coder" }.MaxOutputTokens);
            Assert.Equal(8192, new LlmOptions { Model = "gpt-oss-20b" }.MaxOutputTokens);
            Assert.Equal(8192, new LlmOptions { Model = "qwen3-8b" }.Clone().MaxOutputTokens);
            Assert.Equal(4096, new LlmOptions { Model = "qwen3-8b", ContextWindow = 16384 }.MaxOutputTokens);
            Assert.Equal(4096, new LlmOptions { Model = "gpt-oss-20b", MaxOutputTokens = 4096 }.MaxOutputTokens);
        }
    }
}
