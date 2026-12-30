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
    /// <summary>A small model that goes round in circles begins again, from the files and the conversation as they were before the request.</summary>
    public class FreshStartTests
    {
        const string File = "class Order\n{\n    int Total() => 1;\n}\n";
        const string Request = "Change the total of Order to 3.";

        static (CodingAgent Agent, ToolContext Context) Agent(TempRepo repo, ScriptedLlm llm, string model = "qwen3-8b", System.Action<NexaConfig>? set = null)
        {
            repo.Write("Order.cs", File);
            var config = new NexaConfig();
            config.Llm.Model = model;
            set?.Invoke(config);
            var context = repo.Context(config: config);
            return (new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, "")), context);
        }

        static ScriptedLlm Change(ScriptedLlm llm, string to) =>
            llm.ThenCall("read", new { path = "Order.cs" }).ThenCall("edit", new { path = "Order.cs", old_string = "=> 1;", new_string = $"=> {to};" });

        /// <summary>The third of these calls is refused, and the fifth ends the attempt.</summary>
        static ScriptedLlm Circle(ScriptedLlm llm)
        {
            for (int i = 0; i < 5; i++) llm.ThenCall("grep", new { pattern = "Missing" });
            return llm;
        }

        [Fact]
        public async Task The_request_begins_again_without_a_trace_of_the_first_attempt()
        {
            using var repo = new TempRepo();
            var llm = Change(Circle(Change(new ScriptedLlm().ThenAnswer("Hello."), "2").ThenCall("write", new { path = "New.cs", content = "class New\n{\n}\n" })), "3").ThenAnswer("done");
            var (agent, context) = Agent(repo, llm);
            await agent.RunAsync("Hello", NullAgentObserver.Instance, CancellationToken.None);
            agent.AddNoteForNextTurn("The user likes short code.");

            var result = await agent.RunAsync(Request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal((AgentStopReason.Completed, "done", 11), (result.Reason, result.FinalText, result.Steps)); // 8 and 3
            Assert.Equal(File.Replace("=> 1;", "=> 3;"), repo.Read("Order.cs"));
            Assert.False(System.IO.File.Exists(repo.Path_("New.cs")));
            Assert.Equal(1, context.Stats[AgentStats.RequestStartedAgain]);

            string Sent(int request) => string.Join("\n--\n", llm.Requests[request].Messages.Where(m => m.Role != Roles.System).Select(m => m.Role + ": " + m.Content));
            Assert.Equal(Sent(1), Sent(9)); // with the conversation before it and the note
            Assert.Contains("Hello.", Sent(9));
            Assert.Contains("The user likes short code.", Sent(9));
            Assert.Equal((false, true), (llm.Requests[1].Varied, llm.Requests[9].Varied));
            Assert.Single(agent.Session.History, m => m.Role == Roles.User && m.Content == Request);
            Assert.Single(agent.Undo.ChangedFiles());
        }

        [Fact]
        public async Task It_begins_again_only_once()
        {
            using var repo = new TempRepo();
            var (agent, context) = Agent(repo, Circle(Change(Circle(Change(new ScriptedLlm(), "2")), "4")).ThenAnswer("I am stuck."));

            var result = await agent.RunAsync(Request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal((AgentStopReason.DoomLoop, 14, 1), (result.Reason, result.Steps, context.Stats[AgentStats.RequestStartedAgain]));
            Assert.Contains("=> 4;", repo.Read("Order.cs")); // what the last attempt made stays, as without a second one
        }

        const string Yellow = "Change the total of Order to 3 and use LightYellow for its line.";

        [Fact]
        public async Task What_is_missing_is_said_before_the_request_begins_again()
        {
            using var repo = new TempRepo();
            var llm = Circle(Change(new ScriptedLlm(), "3")).ThenCall("edit", new { path = "Order.cs", old_string = "=> 3;", new_string = "=> 3; // LightYellow" }).ThenAnswer("done").ThenAnswer("OK");
            var (agent, context) = Agent(repo, llm);

            await agent.RunAsync(Yellow, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal((1, 0), (context.Stats[AgentStats.ReviewEarly], context.Stats[AgentStats.RequestStartedAgain]));
            var note = llm.Requests[7].Messages.Last().Content!;
            Assert.StartsWith("[note] NexaCoder looked at your changes so far. This is not done yet:\nThe request names LightYellow, and no file has it", note);
            Assert.EndsWith("Make the change for the first point now with edit or replace_symbol, then build and test.", note);
            Assert.Contains("// LightYellow", repo.Read("Order.cs"));
        }

        [Fact]
        public async Task It_is_said_once_and_a_second_circle_begins_again()
        {
            using var repo = new TempRepo();
            var (agent, context) = Agent(repo, Change(Circle(Circle(Change(new ScriptedLlm(), "3"))), "3").ThenAnswer("done").ThenAnswer("OK").ThenAnswer("OK").ThenAnswer("OK"));

            await agent.RunAsync(Yellow, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal((1, 1), (context.Stats[AgentStats.ReviewEarly], context.Stats[AgentStats.RequestStartedAgain]));
        }

        [Theory]
        [InlineData("qwen3-8b", 8, Yellow, 1)] // half of the steps are used
        [InlineData("qwen3-8b", 40, Yellow, 0)]
        [InlineData("qwen3-8b", 8, Request, 0)] // nothing is missing
        [InlineData("big-model-400b", 8, Yellow, 0)]
        public async Task After_half_of_the_steps_it_is_said_too(string model, int maxSteps, string request, int expected)
        {
            using var repo = new TempRepo();
            var llm = Change(new ScriptedLlm(), "3").ThenCall("glob", new { pattern = "*.cs" }).ThenCall("grep", new { pattern = "Order" }).ThenCall("glob", new { pattern = "*.xaml" });
            var (agent, context) = Agent(repo, llm.ThenAnswer("done").ThenAnswer("OK").ThenAnswer("OK"), model, c => c.Agent.MaxSteps = maxSteps);

            await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(expected, context.Stats[AgentStats.ReviewEarly]);
        }

        [Theory]
        [InlineData("big-model-400b", null, Request, 0)] // a large model finds back more often, and its way there costs more
        [InlineData("big-model-400b", 1, Request, 1)]
        [InlineData("qwen3-8b", 0, Request, 0)]
        [InlineData("qwen3-8b", null, "What does the total of Order mean?", 0)]
        public async Task Only_for_a_change_and_by_the_settings(string model, int? freshStarts, string request, int expected)
        {
            using var repo = new TempRepo();
            var llm = Circle(new ScriptedLlm()).ThenAnswer("one").ThenAnswer("two").ThenAnswer("three").ThenAnswer("four");
            var (agent, context) = Agent(repo, llm, model, c => c.Agent.FreshStarts = freshStarts);

            await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(expected, context.Stats[AgentStats.RequestStartedAgain]);
        }

        [Fact]
        public async Task A_file_that_someone_else_changed_meanwhile_is_not_taken_back()
        {
            using var repo = new TempRepo();
            var llm = Change(new ScriptedLlm(), "2").Then(_ =>
            {
                repo.Write("Order.cs", "// mine\n" + repo.Read("Order.cs"));
                return new ChatResponse { ToolCalls = new[] { new ToolCall("x", "glob", "{\"pattern\":\"*.cs\"}") } };
            });
            var (agent, context) = Agent(repo, Circle(llm).ThenAnswer("I am stuck."));

            var result = await agent.RunAsync(Request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal((AgentStopReason.DoomLoop, 0), (result.Reason, context.Stats[AgentStats.RequestStartedAgain]));
            Assert.StartsWith("// mine", repo.Read("Order.cs"));
        }

        [Theory]
        [InlineData(5, true, 0, true)]
        [InlineData(28, true, 0, true)]
        [InlineData(29, true, 9, false)] // too few steps for another attempt
        [InlineData(20, false, 3, true)]
        [InlineData(19, false, 9, false)]
        [InlineData(20, false, 2, false)] // slow, but not in circles
        public void When_a_new_attempt_is_due(int step, bool blocked, int signs, bool expected)
        {
            var stats = new AgentStats();
            stats.Count(AgentStats.ReadAgain); // of an earlier request
            var fresh = new FreshStart(stats, 40);
            for (int i = 0; i < signs; i++) stats.Count(i % 2 == 0 ? AgentStats.EditUnchanged : AgentStats.ReadAgain);
            Assert.Equal(expected, fresh.IsDue(step, blocked));
        }
    }
}
