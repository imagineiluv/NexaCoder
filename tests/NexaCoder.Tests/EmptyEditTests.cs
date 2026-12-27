using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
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

        /// <summary>
        /// The look at the change is refused as well when the file was not read, and it must not count as the read: an 8B model replaced a class it had never seen,
        /// lost two checks and the comparer with it, and did not find back to them.
        /// </summary>
        [Fact]
        public async Task A_file_that_was_not_read_is_shown_and_not_changed()
        {
            using var repo = new TempRepo();
            var blind = new { path = "Order.cs", symbol = "Order", new_code = "class Order\n{\n    int Total() => 3;\n    int Count() => 0;\n}" };
            var llm = new ScriptedLlm().ThenCall("replace_symbol", blind).ThenCall("edit", Right).ThenAnswer("done");
            var context = await Run(repo, llm);

            Assert.StartsWith("ERROR: Nothing was changed: you did not read Order.cs. This is what it has now, you need not read it:\n", llm.Requests[1].Messages.Last(m => m.Role == Roles.Tool).Content);
            Assert.Equal(File.Replace("=> 1;", "=> 3;"), repo.Read("Order.cs"));
            Assert.Equal(1, context.Stats[AgentStats.EditShownFirst]);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)] // the vote on the first change
        public async Task A_trial_is_no_read(bool onlyCompares)
        {
            using var repo = new TempRepo();
            repo.Write("Order.cs", File);
            var context = repo.Context();
            var trial = context.ForPreview(new System.Collections.Generic.List<ChangePreview>(), onlyCompares);

            Assert.Equal("ERROR: Read Order.cs before modifying it.", (await new EditTool().Run(trial, Right)).Output);
            Assert.False(context.Tracker.HasRead(repo.Path_("Order.cs")));
            Assert.False(context.Tracker.IsShown(repo.Path_("Order.cs")));
        }

        /// <summary>It is looked at before every change, so it must not cost a compilation.</summary>
        [Fact]
        public async Task The_look_at_a_change_compiles_nothing()
        {
            using var repo = new TempRepo();
            repo.Write("Order.cs", File.Replace("=> 2;", "=> Missing;"));
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "Order.cs" });
            var previews = new System.Collections.Generic.List<ChangePreview>();
            var look = context.ForPreview(previews, onlyCompares: true);
            var tool = new EditTool(new SemanticEditCheck(new SemanticWorkspace()));

            Assert.False((await tool.Run(look, Right)).IsError);
            Assert.Equal(0, look.Stats[AgentStats.EditUnchanged]);
            Assert.Equal("ERROR: old_string and new_string are identical", (await tool.Run(look, Same)).Output); // without the errors of the file
            Assert.Equal(1, look.Stats[AgentStats.EditUnchanged]);
            Assert.Empty(previews);
            Assert.Contains("=> 1;", repo.Read("Order.cs"));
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
