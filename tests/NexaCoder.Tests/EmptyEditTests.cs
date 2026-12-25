using System.Linq;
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
    /// <summary>An edit that would leave the file as it is: another answer is asked for, and the model does not get to see the first one again.</summary>
    public class EmptyEditTests
    {
        const string File = "class Order\n{\n    int Total() => 1;\n    int Count() => 2;\n}\n";
        static readonly object Same = new { path = "Order.cs", old_string = "=> 1;", new_string = "=> 1;" };
        static readonly object Right = new { path = "Order.cs", old_string = "=> 1;", new_string = "=> 3;" };

        static async Task<ToolContext> Run(TempRepo repo, ScriptedLlm llm, string model = "qwen3-8b")
        {
            repo.Write("Order.cs", File);
            var config = new NexaConfig();
            config.Llm.Model = model;
            var context = repo.Context(config: config);
            await new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, "")).RunAsync("Change the total of Order.", NullAgentObserver.Instance, CancellationToken.None);
            return context;
        }

        static ScriptedLlm Read() => new ScriptedLlm().ThenCall("read", new { path = "Order.cs" });

        [Fact]
        public async Task The_answer_that_changes_something_is_taken()
        {
            using var repo = new TempRepo();
            var llm = Read().ThenCall("edit", Same).ThenCall("replace_symbol", new { path = "Order.cs", symbol = "Order.Total", new_code = "int Total() => 1;" }).ThenCall("edit", Right).ThenAnswer("done");
            var context = await Run(repo, llm);

            Assert.Equal(File.Replace("=> 1;", "=> 3;"), repo.Read("Order.cs"));
            Assert.Equal(new[] { false, false, true, true, false }, llm.Requests.Take(5).Select(r => r.Varied));
            Assert.Equal(llm.Requests[1].Messages.Count, llm.Requests[3].Messages.Count); // nothing was added to what the model sees
            Assert.DoesNotContain(llm.Requests[4].Messages, m => m.Content?.Contains("identical") == true);
            Assert.Equal((2, 1, 0), (context.Stats[AgentStats.EditAskedAgain], context.Stats[AgentStats.EditAskedAgainOther], context.Stats[AgentStats.EditUnchanged]));
        }

        [Fact]
        public async Task Without_a_better_one_the_first_answer_counts()
        {
            using var repo = new TempRepo();
            var llm = Read().ThenCall("edit", Same).ThenAnswer("All is well.").ThenCall("edit", Same).ThenCall("edit", Right).ThenAnswer("done");
            var context = await Run(repo, llm);

            Assert.StartsWith("ERROR: old_string and new_string are identical.", llm.Requests[4].Messages.Last(m => m.Role == Roles.Tool).Content);
            Assert.Equal((2, 0, 1), (context.Stats[AgentStats.EditAskedAgain], context.Stats[AgentStats.EditAskedAgainOther], context.Stats[AgentStats.EditUnchanged]));
        }

        [Fact]
        public async Task A_large_model_is_told_and_not_asked_again()
        {
            using var repo = new TempRepo();
            var context = await Run(repo, Read().ThenCall("edit", Same).ThenCall("edit", Right).ThenAnswer("done"), "big-model-400b");

            Assert.Equal((0, 1), (context.Stats[AgentStats.EditAskedAgain], context.Stats[AgentStats.EditUnchanged]));
        }
    }
}
